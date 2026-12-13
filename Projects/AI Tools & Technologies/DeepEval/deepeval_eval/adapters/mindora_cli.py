"""Read-only Mindora adapter: asks questions through Mindora's own CLI on a disposable data copy.

Mindora is never imported, patched or reconfigured on disk. For each run:
  1. the frozen snapshot (SQLite database + vault notes) is copied to a fresh temp folder,
  2. `mindora.exe query "<question>" --json` runs with MINDORA__* variables pointing at that copy
     (Mindora's configuration layering reads config.json from MINDORA__DATAPATH, so the live
     %LOCALAPPDATA%\\Mindora\\config.json is never read),
  3. Qdrant is pointed at an unused port, so retrieval is keyword-only (FTS5/BM25) and no
     vector collection is read or written; the receiver, sync watcher and email intake are off,
  4. the raw JSON is stored as returned and normalized into an AppResponse.
The copy absorbs Mindora's own audit writes ("query.answered"); the isolation check counts them.
"""
from __future__ import annotations

import json
import os
import re
import shutil
import sqlite3
import subprocess
import time
from pathlib import Path
from typing import Any

from ..common import AppResponse, expand, sha256_file

MARKER = re.compile(r"\[(\d+)\]")


def retrieval_strategy(raw: dict[str, Any]) -> str | None:
    """Route plus what actually ran, read from Mindora's trace, e.g.
    'Hybrid (dense off: lexical only)'."""
    for t in raw.get("Trace") or []:
        m = re.search(r"retrieved \d+ chunk\(s\) via (.+)$", str(t))
        if m:
            return m.group(1).strip()
    return raw.get("route")


def normalize(case_id: str, question: str, raw: dict[str, Any], elapsed_ms: int) -> AppResponse:
    """Map Mindora's `query --json` payload to an AppResponse.

    retrieved_contexts = evidence[].Text, in Mindora's order (the passages the answer step saw).
    cited_sources      = sources of the [n] markers present in the answer text. Citations[] lists
                         every passage in context whether cited or not, so it is not used as-is.
    In an abstention Mindora prints source excerpts with [n] markers; those markers are kept in
    citation_markers but the checks do not count them as citations of an answer.
    """
    evidence = raw.get("evidence") or []
    citations = raw.get("Citations") or []
    text = raw.get("Text") or ""
    by_number = {c.get("Number"): c.get("SourceUri") or "" for c in citations}
    markers = [int(n) for n in MARKER.findall(text)]
    cited = list(dict.fromkeys(by_number[n] for n in markers if n in by_number))
    diag = raw.get("Diagnostics") or {}
    return AppResponse(
        case_id=case_id,
        user_input=question,
        response=text,
        retrieved_contexts=[e.get("Text") or "" for e in evidence],
        retrieved_sources=[e.get("SourceUri") or "" for e in evidence],
        cited_sources=cited,
        citation_markers=markers,
        abstained=bool(raw.get("InsufficientEvidence")) or not text.strip(),
        grounding_validated=raw.get("GroundingValidated"),
        route=raw.get("route"),
        retrieval_strategy=retrieval_strategy(raw),
        generator=raw.get("Generator"),
        draft=diag.get("Draft"),
        rejection_stage=diag.get("Stage"),
        elapsed_ms=elapsed_ms,
        metadata={
            "trace": raw.get("Trace"),
            "claim_checks": diag.get("ClaimChecks"),
            "diagnostic_reason": diag.get("Reason"),
            "untrusted_spans_removed": diag.get("UntrustedSpansRemoved"),
            "conflicts": len(raw.get("Conflicts") or []),
            "llm_calls": raw.get("LlmCalls"),
            "retrieval_calls": raw.get("RetrievalCalls"),
            "knowledge_scope": raw.get("KnowledgeScope"),
        },
    )


class MindoraCli:
    """Adapter interface: prepare() -> per-run state, ask(question) -> AppResponse, finish()."""

    name = "mindora_cli"

    def __init__(self, cfg: dict[str, Any]):
        self.cfg = cfg
        self.exe = expand(cfg["executable"])
        self.work: Path | None = None
        self.env: dict[str, str] = {}

    # --------------------------------------------------------------- identity
    def identity(self) -> dict[str, Any]:
        """Hashes of the executable and its main assemblies, for the run manifest."""
        out = {"executable": str(self.exe), "executable_sha256": sha256_file(self.exe)}
        for name in self.cfg.get("hash_alongside", []):
            p = self.exe.parent / name
            if p.exists():
                out[f"{name}_sha256"] = sha256_file(p)
        return out

    def verify_executable(self) -> dict[str, Any]:
        ident = self.identity()
        want = self.cfg.get("executable_sha256")
        if want and ident["executable_sha256"] != want:
            raise SystemExit(f"executable SHA-256 {ident['executable_sha256']} differs from configured {want}; refusing to run")
        want_dll = self.cfg.get("mindora.dll_sha256")
        if want_dll and ident.get("mindora.dll_sha256") != want_dll:
            raise SystemExit(f"mindora.dll SHA-256 {ident.get('mindora.dll_sha256')} differs from configured {want_dll}; refusing to run")
        return ident

    # --------------------------------------------------------------- run
    def prepare(self, run_id: str, snapshot_dir: Path) -> dict[str, Any]:
        root = expand(self.cfg["work_root"]) / run_id
        if root.exists():
            raise RuntimeError(f"work folder already exists: {root}")
        data, vault = root / "data", root / "vault"
        shutil.copytree(snapshot_dir / "data", data)
        shutil.copytree(snapshot_dir / "vault", vault)
        for f in root.rglob("*"):  # the snapshot is read-only; the working copy must be writable
            if f.is_file():
                os.chmod(f, 0o644)
        env = dict(os.environ)
        env.update(self.cfg.get("env", {}))
        env["MINDORA__DATAPATH"] = str(data)
        env["MINDORA__VAULTPATH"] = str(vault)
        self.work, self.env = root, env
        return {"work_dir": str(root), "data_copy": str(data), "vault_copy": str(vault),
                "audit_rows_before": audit_count(data / "mindora.db"),
                "isolation_env": {k: env[k] for k in sorted(env) if k.upper().startswith("MINDORA__")}}

    def ask(self, case_id: str, question: str, raw_dir: Path) -> AppResponse:
        t0 = time.monotonic()
        try:
            p = subprocess.run([str(self.exe), "query", question, "--json"], env=self.env, capture_output=True,
                               text=True, encoding="utf-8", timeout=self.cfg.get("query_timeout_s", 300))
            ms = int((time.monotonic() - t0) * 1000)
            (raw_dir / f"{case_id}.json").write_text(p.stdout, encoding="utf-8")
            if p.stderr.strip():
                (raw_dir / f"{case_id}.stderr.txt").write_text(p.stderr, encoding="utf-8")
            if p.returncode != 0:
                return AppResponse(case_id, question, elapsed_ms=ms, error=f"exit {p.returncode}: {p.stderr[-500:]}")
            return normalize(case_id, question, json.loads(p.stdout), ms)
        except Exception as e:  # recorded, never hidden
            return AppResponse(case_id, question, elapsed_ms=int((time.monotonic() - t0) * 1000), error=repr(e)[:500])

    def finish(self) -> dict[str, Any]:
        assert self.work is not None
        db = self.work / "data" / "mindora.db"
        return {"audit_rows_after": audit_count(db), "query_answered_rows": audit_count(db, "query.answered")}


def audit_count(db: Path, event: str | None = None) -> int | None:
    """Rows in Mindora's append-only audit table of a *copy*, opened read-only."""
    if not db.exists():
        return None
    con = sqlite3.connect(f"file:{db.as_posix()}?mode=ro", uri=True)
    try:
        if event:
            return con.execute("select count(*) from audit where event = ?", (event,)).fetchone()[0]
        return con.execute("select count(*) from audit").fetchone()[0]
    finally:
        con.close()
