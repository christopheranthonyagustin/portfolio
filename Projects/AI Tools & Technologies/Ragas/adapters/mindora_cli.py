"""Mindora adapter: asks Mindora through its own CLI and maps the JSON to EvaluationRecord.

Mindora is never imported, patched or reconfigured. For each run the adapter:
  1. copies the snapshot's data folder (SQLite + FTS) to a fresh temp folder; Mindora's own audit
     writes ("query.answered") land in that copy, so the snapshot never changes;
  2. runs `mindora.exe query "<question>" --json` with MINDORA__* variables pointing at the copy;
     Qdrant is pointed at an unused port, so retrieval is keyword-only (FTS5/BM25);
  3. saves the raw JSON and returns a normalized record.
Field mapping is documented in docs/ADAPTER_CONTRACT.md ("Mindora mapping").
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import time
from pathlib import Path
from typing import Any

from ragas_eval.contract import EvaluationRecord
from ragas_eval.integrity import expand, sha256_file


def normalize(case_id: str, question: str, raw: dict[str, Any], elapsed_ms: int) -> EvaluationRecord:
    """Map Mindora's `query --json` payload to the common format.

    retrieved_contexts = evidence[].Text (the passages the answer step was given).
    cited_sources      = sources of the [n] markers in the answer text. Citations[] lists every
                         passage in context, cited or not, so it is not used as-is.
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
    return EvaluationRecord(
        case_id=case_id, user_input=question, response=text,
        retrieved_contexts=[e.get("Text") or "" for e in evidence],
        retrieved_sources=[e.get("SourceUri") or "" for e in evidence],
        cited_sources=cited,
        insufficient_evidence=raw.get("InsufficientEvidence"),
        grounding_validated=raw.get("GroundingValidated"),
        route=raw.get("route"), generator=raw.get("Generator"), keyword_only=keyword_only,
        elapsed_ms=elapsed_ms,
        metadata={"llm_calls": raw.get("LlmCalls"), "retrieval_calls": raw.get("RetrievalCalls")},
    )


class MindoraCliAdapter:
    name = "mindora_cli"

    def __init__(self, cfg: dict[str, Any]):
        self.cfg = cfg
        self.exe = expand(os.environ.get("MINDORA_EXE") or cfg["mindora_exe"])
        self.env: dict[str, str] | None = None

    def describe(self) -> dict[str, Any]:
        return {"adapter": self.name, "application": "Mindora", "interface": "mindora query --json (CLI)",
                "mindora_exe": str(self.exe), "mindora_exe_sha256": sha256_file(self.exe) if self.exe.exists() else None,
                "mindora_env": self.cfg.get("mindora_env", {}),
                "retrieval": "keyword-only unless mindora_env points Qdrant at a real collection"}

    def verify(self) -> None:
        if not self.exe.exists():
            raise SystemExit(f"Mindora executable not found: {self.exe} (set MINDORA_EXE or config mindora_exe)")
        want = self.cfg.get("mindora_exe_sha256")
        got = sha256_file(self.exe)
        if want and got != want:
            raise SystemExit(f"Mindora exe SHA-256 {got} differs from the pinned {want}; refusing to run. "
                             "Change mindora_exe and mindora_exe_sha256 together to evaluate another build.")

    def prepare(self, run_dir: Path, run_id: str) -> None:
        work = expand(self.cfg["work_root"]) / run_id / "data"
        if work.exists():
            raise SystemExit(f"work folder already exists: {work}")
        shutil.copytree(expand(self.cfg["data_dir"]), work, ignore=shutil.ignore_patterns("logs", "temp", "backups", "inbox"))
        for f in work.rglob("*"):  # the snapshot is read-only; the working copy must be writable
            if f.is_file():
                os.chmod(f, 0o644)
        env = dict(os.environ)
        env.update(self.cfg.get("mindora_env", {}))
        env["MINDORA__DATAPATH"] = str(work)
        env["MINDORA__VAULTPATH"] = str(expand(self.cfg["corpus_dir"]))
        self.env = env

    def ask(self, case: dict[str, Any], raw_dir: Path) -> EvaluationRecord:
        assert self.env is not None, "prepare() first"
        t0 = time.monotonic()
        try:
            p = subprocess.run([str(self.exe), "query", case["user_input"], "--json"], env=self.env,
                               capture_output=True, text=True, encoding="utf-8",
                               timeout=self.cfg.get("query_timeout_s", 300))
            ms = int((time.monotonic() - t0) * 1000)
            (raw_dir / f"{case['id']}.json").write_text(p.stdout, encoding="utf-8")
            if p.returncode != 0:
                return EvaluationRecord(case["id"], case["user_input"], elapsed_ms=ms, error=f"exit {p.returncode}: {p.stderr[-500:]}")
            return normalize(case["id"], case["user_input"], json.loads(p.stdout), ms)
        except Exception as e:
            return EvaluationRecord(case["id"], case["user_input"], elapsed_ms=int((time.monotonic() - t0) * 1000), error=repr(e)[:500])
