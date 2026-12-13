"""Replay adapter: reads answers that were already recorded in the common format (JSONL of
EvaluationRecord fields), keyed by case id.

Use it when an application cannot be called directly from the evaluation machine (another team
exports its answers), to re-evaluate archived answers, or to demonstrate the framework without a
live application. It proves nothing about the application beyond the recorded answers.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any

from ragas_eval.contract import EvaluationRecord
from ragas_eval.integrity import expand, sha256_file


class ReplayAdapter:
    name = "replay"

    def __init__(self, cfg: dict[str, Any]):
        self.cfg = cfg
        self.path = expand(cfg["responses_file"])
        self.records: dict[str, dict[str, Any]] = {}

    def describe(self) -> dict[str, Any]:
        return {"adapter": self.name, "application": self.cfg.get("application", "recorded answers"),
                "interface": "pre-recorded JSONL", "responses_file": self.cfg["responses_file"],
                "responses_sha256": sha256_file(self.path) if self.path.exists() else None}

    def verify(self) -> None:
        if not self.path.exists():
            raise SystemExit(f"responses file not found: {self.path}")
        want = self.cfg.get("responses_sha256")
        if want and sha256_file(self.path) != want:
            raise SystemExit("responses file changed since it was pinned; refusing to run")

    def prepare(self, run_dir: Path, run_id: str) -> None:
        for line in self.path.read_text(encoding="utf-8").splitlines():
            if line.strip():
                d = json.loads(line)
                self.records[d["case_id"]] = d

    def ask(self, case: dict[str, Any], raw_dir: Path) -> EvaluationRecord:
        d = self.records.get(case["id"])
        if d is None:
            return EvaluationRecord(case["id"], case["user_input"], error="no recorded answer for this case")
        (raw_dir / f"{case['id']}.json").write_text(json.dumps(d, ensure_ascii=False, indent=2), encoding="utf-8")
        d = {**d, "user_input": d.get("user_input", case["user_input"])}
        d.setdefault("metadata", {})
        return EvaluationRecord(**d)
