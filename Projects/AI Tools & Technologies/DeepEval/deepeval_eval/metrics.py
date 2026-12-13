"""Metric selection and test-case construction.

Selected (DeepEval 4.3.7 classes, all LLM-as-a-judge, default threshold 0.5, higher is better):
  faithfulness          FaithfulnessMetric        input, actual_output, retrieval_context
                        (default: a claim fails only if CONTRADICTED; 'idk' claims pass)
  faithfulness_strict   FaithfulnessMetric(penalize_ambiguous_claims=True): unsupported claims fail
  answer_relevancy      AnswerRelevancyMetric     input, actual_output
  contextual_relevancy  ContextualRelevancyMetric input, retrieval_context
  contextual_precision  ContextualPrecisionMetric input, expected_output, retrieval_context
  contextual_recall     ContextualRecallMetric    input, expected_output, retrieval_context
  hallucination         HallucinationMetric       input, actual_output, context (trusted reference
                        contexts, NOT the retrieved passages; separate experiment)
  geval_correctness     GEval, fixed evaluation_steps, input/actual_output/expected_output
  geval_evidence        GEval, fixed evaluation_steps: abstention, false premise, conflicts
Not used: summarization, bias/toxicity, agentic and multi-turn metrics (no such behaviour to
measure), Jev/System One and hybrid eval modes (external service), Confident AI.
"""
from __future__ import annotations

from typing import Any

import deepeval_eval  # noqa: F401
from deepeval.metrics import (AnswerRelevancyMetric, ContextualPrecisionMetric, ContextualRecallMetric,
                              ContextualRelevancyMetric, FaithfulnessMetric, GEval, HallucinationMetric)
from deepeval.test_case import LLMTestCase

try:  # 4.x name
    from deepeval.test_case import SingleTurnParams as P
except ImportError:  # older name
    from deepeval.test_case import LLMTestCaseParams as P

RETRIEVER = ["contextual_relevancy", "contextual_precision", "contextual_recall"]
GENERATOR = ["faithfulness", "faithfulness_strict", "answer_relevancy"]
REFERENCE = ["hallucination", "geval_correctness", "geval_evidence"]
ALL = GENERATOR + RETRIEVER + REFERENCE

CORRECTNESS_STEPS = [
    "Read the expected output: it is the trusted correct answer to the input question.",
    "List the facts in the expected output that answer the question (values, dates, names, conditions, who may or may not do something).",
    "Check whether the actual output states each of those facts; a fact that is missing or stated differently counts against the answer.",
    "Heavily penalize any statement in the actual output that contradicts the expected output.",
    "If the expected output says the information is not available, the actual output is correct only if it also says it is not available and does not invent a value.",
    "Ignore citation markers like [1] and boilerplate notes about evidence status.",
]

EVIDENCE_STEPS = [
    "Decide from the expected output which behaviour is correct: answer, refuse because the information is missing, correct a false premise in the question, or explain conflicting or superseded documents.",
    "If the question contains a false premise, the actual output must reject it AND state the correct facts from the expected output; only refusing or saying it cannot verify is NOT a correction.",
    "If the information is missing, the actual output must say so and must not guess a value.",
    "If documents conflict or one supersedes another, the actual output must give the current value and should mention the older value as superseded.",
    "If a direct answer is expected, the actual output must answer; saying it could not verify an answer is a failure.",
    "Ignore citation markers like [1] and boilerplate notes about evidence status.",
]


def build(name: str, judge, threshold: float = 0.5):
    common = dict(model=judge, threshold=threshold, async_mode=True)
    qag = dict(common, include_reason=True)
    if name == "faithfulness":
        return FaithfulnessMetric(**qag)
    if name == "faithfulness_strict":
        # 'idk' (neither supported nor contradicted) claims count against the answer
        return FaithfulnessMetric(penalize_ambiguous_claims=True, **qag)
    if name == "answer_relevancy":
        return AnswerRelevancyMetric(**qag)
    if name == "contextual_relevancy":
        return ContextualRelevancyMetric(**qag)
    if name == "contextual_precision":
        return ContextualPrecisionMetric(**qag)
    if name == "contextual_recall":
        return ContextualRecallMetric(**qag)
    if name == "hallucination":
        return HallucinationMetric(**qag)
    if name == "geval_correctness":
        return GEval(name="Correctness", evaluation_steps=CORRECTNESS_STEPS,
                     evaluation_params=[P.INPUT, P.ACTUAL_OUTPUT, P.EXPECTED_OUTPUT], **common)
    if name == "geval_evidence":
        return GEval(name="EvidenceHandling", evaluation_steps=EVIDENCE_STEPS,
                     evaluation_params=[P.INPUT, P.ACTUAL_OUTPUT, P.EXPECTED_OUTPUT], **common)
    raise SystemExit(f"unknown metric {name}")


def test_case(user_input: str, actual_output: str, expected_output: str | None = None,
              retrieval_context: list[str] | None = None, context: list[str] | None = None) -> LLMTestCase:
    return LLMTestCase(input=user_input, actual_output=actual_output, expected_output=expected_output,
                       retrieval_context=retrieval_context or None, context=context or None)


def _dump(v: Any) -> Any:
    if hasattr(v, "model_dump"):
        return v.model_dump()
    if isinstance(v, list):
        return [_dump(x) for x in v]
    return v


def evidence_of(metric) -> dict[str, Any]:
    """The intermediate judgements a metric kept (claims, truths, statements, verdicts...)."""
    out = {}
    for attr in ("claims", "truths", "statements", "verdicts", "verdicts_list", "evaluation_steps"):
        v = getattr(metric, attr, None)
        if v is not None:
            out[attr] = _dump(v)
    n = None
    if "verdicts" in out and isinstance(out["verdicts"], list):
        n = len(out["verdicts"])
    elif "verdicts_list" in out and isinstance(out["verdicts_list"], list):
        n = sum(len(x.get("verdicts", [])) if isinstance(x, dict) else 0 for x in out["verdicts_list"])
    out["verdict_count"] = n
    return out
