"""Deterministic evaluators for the demo questions (no LLM judge). Each expected fact is a regex the answer must match."""
from __future__ import annotations

import json
import re
from pathlib import Path

DATASET_FILE = Path(__file__).resolve().parents[3] / "examples" / "evaluation" / "orion-demo-dataset.json"


def load_dataset(path: Path = DATASET_FILE) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def expected_facts(dataset: dict | None = None) -> dict[str, list[str]]:
    ds = dataset or load_dataset()
    return {item["input"]["question"]: item["expected_output"]["required_facts"] for item in ds["items"]}


def answers_question(question: str, answer_text: str, dataset: dict | None = None) -> dict:
    facts = expected_facts(dataset).get(question, [])
    missing = [rx for rx in facts if not re.search(rx, answer_text)]
    return {"value": 0.0 if missing else 1.0,
            "comment": "all expected facts present" if not missing else f"missing {missing}"}
