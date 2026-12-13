"""Runs DeepEval metrics one at a time (metric.a_measure) with a timeout, recording every outcome.

`evaluate()` is not used for scoring: it hides per-call failures behind ErrorConfig and prints to the
console. Measuring each metric directly gives an exact count of successful calls, failed calls,
invalid structured outputs and timeouts, which the judge-reliability report needs.
"""
from __future__ import annotations

import asyncio
import math
import time
from typing import Any

from . import metrics as M
from .judge import JudgeCallLog


def fields_for(name: str, case: dict[str, Any], r: Any) -> dict[str, Any]:
    """LLMTestCase fields per metric. expected_output is the dataset reference; `context` (trusted
    ground truth for HallucinationMetric) is the dataset's reference_contexts."""
    base = dict(user_input=r.user_input, actual_output=r.response or "")
    if name in ("faithfulness", "faithfulness_strict", "contextual_relevancy"):
        return {**base, "retrieval_context": r.retrieved_contexts}
    if name in ("contextual_precision", "contextual_recall"):
        return {**base, "expected_output": case["reference"], "retrieval_context": r.retrieved_contexts}
    if name == "hallucination":
        return {**base, "context": case["reference_contexts"]}
    if name in ("geval_correctness", "geval_evidence"):
        return {**base, "expected_output": case["reference"]}
    return base


async def measure(name: str, judge, tc_fields: dict[str, Any], timeout_s: float, threshold: float = 0.5) -> dict[str, Any]:
    log: JudgeCallLog = judge.log
    first = len(log.calls)
    t0 = time.monotonic()
    metric = M.build(name, judge, threshold)
    try:
        if not tc_fields.get("actual_output") and name not in M.RETRIEVER:
            return {"status": "skipped: empty answer", "score": None}
        if "retrieval_context" in tc_fields and not tc_fields["retrieval_context"]:
            return {"status": "skipped: no retrieved context", "score": None}
        tc = M.test_case(**tc_fields)
        await asyncio.wait_for(metric.a_measure(tc, _show_indicator=False), timeout=timeout_s)
        score = metric.score
        ok = isinstance(score, (int, float)) and not math.isnan(score)
        ev = M.evidence_of(metric)
        status = "ok" if ok else "nan"
        # QAG metrics expect one verdict per extracted claim/statement; a shorter list means the judge
        # silently dropped items and DeepEval scored only what came back
        items = ev.get("claims") if "claims" in ev else ev.get("statements")
        if ok and isinstance(items, list) and isinstance(ev.get("verdicts"), list) and len(items) != len(ev["verdicts"]):
            ev["verdict_count_mismatch"] = f"{len(ev['verdicts'])} verdicts for {len(items)} items"
        if ok and ev.get("verdict_count") == 0 and name not in ("geval_correctness", "geval_evidence"):
            status = "ok-vacuous"  # no verdicts: DeepEval returns its empty default (1.0)
        res = {"status": status, "score": round(float(score), 4) if ok else None,
               "success": bool(metric.success) if ok else None, "reason": (metric.reason or "")[:600] or None,
               "evidence": ev}
    except asyncio.TimeoutError:
        res = {"status": "error: timeout", "score": None}
    except Exception as e:
        res = {"status": f"error: {type(e).__name__}: {str(e)[:300]}", "score": None}
    calls = log.calls[first:]
    res["seconds"] = round(time.monotonic() - t0, 1)
    res["judge_calls"] = len(calls)
    res["judge_invalid_outputs"] = sum(1 for c in calls if c["outcome"] == "invalid_output")
    res["judge_timeouts"] = sum(1 for c in calls if c["outcome"] == "timeout")
    return res


def tally(results: list[dict[str, Any]]) -> dict[str, int]:
    return {
        "metric_calls": len(results),
        "ok": sum(1 for x in results if x["status"] == "ok"),
        "ok_vacuous": sum(1 for x in results if x["status"] == "ok-vacuous"),
        "failed": sum(1 for x in results if x["status"].startswith("error")),
        "skipped": sum(1 for x in results if x["status"].startswith("skipped")),
        "nan": sum(1 for x in results if x["status"] == "nan"),
        "timeouts": sum(1 for x in results if x["status"] == "error: timeout"),
        "invalid_structured_outputs": sum(x.get("judge_invalid_outputs", 0) for x in results),
    }
