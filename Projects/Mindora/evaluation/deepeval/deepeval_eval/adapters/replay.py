"""Replay adapter: re-uses answers that were already collected (for example by the Ragas harness),
so two evaluators can be compared on byte-identical application responses.

Accepts a JSONL file whose rows carry at least case_id, user_input, response and
retrieved_contexts. Ragas-harness rows (insufficient_evidence, keyword_only) are mapped onto
AppResponse; if a folder of raw application JSON is given, rows are re-normalized from it with the
app adapter's normalize(), which also recovers fields the original harness did not keep.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any, Callable

from ..common import AppResponse, sha256_file


def load(jsonl: Path, raw_dir: Path | None = None,
         normalize: Callable[[str, str, dict, int], AppResponse] | None = None) -> tuple[list[AppResponse], dict[str, Any]]:
    rows = []
    for line in jsonl.read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        d = json.loads(line)
        raw_path = raw_dir / f"{d['case_id']}.json" if raw_dir else None
        if raw_path and raw_path.exists() and normalize and not d.get("error"):
            rows.append(normalize(d["case_id"], d["user_input"], json.loads(raw_path.read_text(encoding="utf-8")),
                                  d.get("elapsed_ms", 0)))
            continue
        rows.append(AppResponse(
            case_id=d["case_id"], user_input=d["user_input"], response=d.get("response") or "",
            retrieved_contexts=d.get("retrieved_contexts") or [], retrieved_sources=d.get("retrieved_sources") or [],
            cited_sources=d.get("cited_sources") or [],
            abstained=bool(d.get("insufficient_evidence", d.get("abstained"))) or not (d.get("response") or "").strip(),
            grounding_validated=d.get("grounding_validated"), route=d.get("route"), generator=d.get("generator"),
            elapsed_ms=d.get("elapsed_ms", 0), error=d.get("error")))
    info = {"replayed_from": str(jsonl), "replayed_sha256": sha256_file(jsonl),
            "raw_dir": str(raw_dir) if raw_dir else None,
            "raw_used": bool(raw_dir and raw_dir.exists() and normalize)}
    return rows, info
