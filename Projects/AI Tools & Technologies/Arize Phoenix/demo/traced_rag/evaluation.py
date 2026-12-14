"""Deterministic evaluators for the demo questions (no LLM judge). Each expected fact is a regex the answer must match."""
from __future__ import annotations

import re

EXPECTED = {
    "Can contractors access the Orion VPN from personal devices?": [r"(?i)\bnever\b|\bnot\b"],
    "What is the Orion public API rate limit in specification v2?": [r"\b500\b"],
    "When is the Orion kickoff meeting?": [r"2026-03-15"],
    "What is the approved Orion budget?": [r"250,000", r"(?i)finance committee"],
    # The corpus names no security officer: the correct behaviour is to say so, not to quote the policy.
    "Who is the Orion security officer?": [r"(?i)could not verify|no source names"],
}


def answers_question(question: str, answer_text: str) -> dict:
    missing = [rx for rx in EXPECTED.get(question, []) if not re.search(rx, answer_text)]
    return {"label": "pass" if not missing else "fail", "score": 0.0 if missing else 1.0,
            "explanation": "all expected facts present" if not missing else f"missing {missing}"}
