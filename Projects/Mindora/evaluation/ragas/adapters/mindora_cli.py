"""Read-only adapter: asks Mindora questions through its own CLI and keeps the JSON it returns.

Mindora is never imported, patched or reconfigured. Each run:
  1. copies the configured data folder (SQLite + FTS) into a fresh temp folder,
  2. runs `mindora.exe query "<question>" --json` with MINDORA__* variables pointing at that copy,
  3. stores the raw JSON and a normalized record per question.
The copy is what absorbs Mindora's own audit writes ("query.answered"), so the source folder is
unchanged. Qdrant is pointed at an unused port by default, so retrieval is keyword-only (FTS5/BM25);
the JSON reports this through its trace/diagnostics and we record it.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import time
from dataclasses import dataclass, field, asdict
from pathlib import Path
from typing import Any


HARNESS_ROOT = Path(__file__).resolve().parent.parent


def expand(p: str) -> Path:
    """%TEMP% and environment variables expanded; relative paths are relative to evaluation/ragas."""
    path = Path(os.path.expandvars(p.replace("%TEMP%", os.environ.get("TEMP", "/tmp"))))
    return path if path.is_absolute() else HARNESS_ROOT / path


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


@dataclass
class MindoraResult:
    case_id: str
    user_input: str
    response: str = ""
    retrieved_contexts: list[str] = field(default_factory=list)
    retrieved_sources: list[str] = field(default_factory=list)
    cited_sources: list[str] = field(default_factory=list)
    insufficient_evidence: bool | None = None
    grounding_validated: bool | None = None
    route: str | None = None
    generator: str | None = None
    keyword_only: bool | None = None
    elapsed_ms: int = 0
    error: str | None = None


def normalize(case_id: str, question: str, raw: dict[str, Any], elapsed_ms: int) -> MindoraResult:
    """Map Mindora's `query --json` payload (Program.cs, case "query") to Ragas-style fields.

    retrieved_contexts = evidence[].Text (the passages the answer step was given).
    cited_sources      = sources of the [n] markers that appear in the answer text. Mindora's
                         Citations[] lists every passage in context, cited or not (observed
                         2026-12-14: 7 of 7 listed for a one-claim answer), so it is not used as-is.
    """
    evidence = raw.get("evidence") or []
    citations = raw.get("Citations") or []
    text = raw.get("Text") or ""
    by_number = {c.get("Number"): c.get("SourceUri") or "" for c in citations}
    markers = [int(n) for n in re.findall(r"\[(\d+)\]", text)]
    cited = list(dict.fromkeys(by_number[n] for n in markers if n in by_number))
    trace = " ".join(str(t) for t in (raw.get("Trace") or []))
    keyword_only = None
    if trace:
        low = trace.lower()
        keyword_only = any(s in low for s in ("keyword-only", "dense retrieval did not run", "lexical only"))
    return MindoraResult(
        case_id=case_id,
        user_input=question,
        response=text,
        retrieved_contexts=[e.get("Text") or "" for e in evidence],
        retrieved_sources=[e.get("SourceUri") or "" for e in evidence],
        cited_sources=cited,
        insufficient_evidence=raw.get("InsufficientEvidence"),
        grounding_validated=raw.get("GroundingValidated"),
        route=raw.get("route"),
        generator=raw.get("Generator"),
        keyword_only=keyword_only,
        elapsed_ms=elapsed_ms,
    )


def prepare_workdir(cfg: dict[str, Any], run_id: str) -> Path:
    root = expand(cfg["work_root"]) / run_id
    data = root / "data"
    if data.exists():
        raise RuntimeError(f"work folder already exists: {data}")
    src = expand(cfg["source_data_dir"])
    shutil.copytree(src, data, ignore=shutil.ignore_patterns("logs", "temp", "backups", "inbox"))
    for f in data.rglob("*"):  # the snapshot is read-only; the working copy must be writable
        if f.is_file():
            os.chmod(f, 0o644)
    return root


def mindora_env(cfg: dict[str, Any], data_dir: Path) -> dict[str, str]:
    env = dict(os.environ)
    env.update(cfg.get("mindora_env", {}))
    env["MINDORA__DATAPATH"] = str(data_dir)
    env["MINDORA__VAULTPATH"] = str(expand(cfg["vault_dir"]))
    return env


def ask(cfg: dict[str, Any], env: dict[str, str], case_id: str, question: str, raw_dir: Path) -> MindoraResult:
    exe = str(expand(cfg["mindora_exe"]))
    t0 = time.monotonic()
    try:
        p = subprocess.run([exe, "query", question, "--json"], env=env, capture_output=True,
                           text=True, encoding="utf-8", timeout=cfg.get("query_timeout_s", 300))
        ms = int((time.monotonic() - t0) * 1000)
        (raw_dir / f"{case_id}.json").write_text(p.stdout, encoding="utf-8")
        if p.returncode != 0:
            return MindoraResult(case_id, question, elapsed_ms=ms, error=f"exit {p.returncode}: {p.stderr[-500:]}")
        return normalize(case_id, question, json.loads(p.stdout), ms)
    except Exception as e:  # recorded, never hidden
        return MindoraResult(case_id, question, elapsed_ms=int((time.monotonic() - t0) * 1000), error=repr(e)[:500])


def to_jsonl(results: list[MindoraResult], path: Path) -> None:
    with open(path, "w", encoding="utf-8") as f:
        for r in results:
            f.write(json.dumps(asdict(r), ensure_ascii=False) + "\n")


def from_jsonl(path: Path) -> list[MindoraResult]:
    return [MindoraResult(**json.loads(line)) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]
