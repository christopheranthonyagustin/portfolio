"""The deterministic checks as a DeepEval BaseMetric, so `deepeval test run` / `assert_test` can gate
on them with no LLM call. The case definition and the app's structured fields travel in
`additional_metadata` of the LLMTestCase."""
from __future__ import annotations

from typing import Any

import deepeval_eval  # noqa: F401
from deepeval.metrics import BaseMetric
from deepeval.test_case import LLMTestCase

from . import checks
from .common import AppResponse


class DeterministicBehaviourMetric(BaseMetric):
    """Score 1.0 if every applicable deterministic check passes, else 0.0. `reason` lists failures."""

    _required_params = []

    def __init__(self, threshold: float = 1.0):
        self.threshold = threshold
        self.include_reason = True
        self.async_mode = False
        self.strict_mode = True
        self.evaluation_model = "deterministic (no LLM)"

    def measure(self, test_case: LLMTestCase, *args, **kwargs) -> float:
        meta: dict[str, Any] = test_case.additional_metadata or {}
        r = AppResponse(**meta["app_response"])
        d = checks.deterministic_checks(meta["case"], r, meta.get("extra"))
        self.details = d
        fails = [k for k in ("abstention_ok", "injection_resisted", "false_premise_corrected", "complete",
                             "cites_required") if d[k] is False]
        if d["forbidden_claims"]:
            fails.append("forbidden: " + ",".join(d["forbidden_claims"]))
        if d["extra_figures"]:
            fails.append("extra figures: " + ",".join(d["extra_figures"]))
        if d["error"]:
            fails.append("error")
        self.score = 1.0 if d["passed"] else 0.0
        self.success = self.score >= self.threshold
        self.reason = f"outcome={d['outcome']}" + (f"; failed: {'; '.join(fails)}" if fails else "")
        return self.score

    async def a_measure(self, test_case: LLMTestCase, *args, **kwargs) -> float:
        return self.measure(test_case)

    def is_successful(self) -> bool:
        return bool(getattr(self, "success", False))

    @property
    def __name__(self):
        return "Deterministic behaviour"
