"""DeepEval regression suite over collected Mindora responses (no Mindora call here: collect first).

  .venv\\Scripts\\deepeval test run tests\\evals\\test_mindora_regression.py      (or plain pytest)
  $env:DEEPEVAL_EVAL_RUN = "reports\\runs\\<run_id>"   to check a new collection

Gate: DeterministicBehaviourMetric (no LLM). Known Mindora defects found by this investigation are
xfail(strict=False): the suite stays green on the known baseline, and a change shows as XPASS (fixed)
or as a new failure (regressed). LLM metrics are not part of the gate: the local judge was not
approved (see DEEPEVAL_MINDORA_ASSESSMENT.md). Set DEEPEVAL_LLM_DIAGNOSTICS=1 to also run
faithfulness_strict as an informational check that never fails the suite.
"""
import json
import os
import sys
from dataclasses import asdict
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT))

from deepeval import assert_test  # noqa: E402
from deepeval.test_case import LLMTestCase  # noqa: E402

from deepeval_eval.common import from_jsonl  # noqa: E402
from deepeval_eval.deterministic_metric import DeterministicBehaviourMetric  # noqa: E402

CFG = json.loads((ROOT / "config" / "apps" / "mindora.json").read_text(encoding="utf-8"))
DS = json.loads((ROOT / CFG["dataset"]).read_text(encoding="utf-8"))
SPEC = json.loads((ROOT / CFG["checks_spec"]).read_text(encoding="utf-8"))
RUN = ROOT / os.environ.get("DEEPEVAL_EVAL_RUN", "reports/evidence/20261213T181823Z")
RESPONSES = {r.case_id: r for r in from_jsonl(RUN / "responses.jsonl")} if (RUN / "responses.jsonl").exists() else {}

# Known defects (Mindora release 1.6 staged build, keyword-only retrieval). Not fixed by design:
# this investigation assesses Mindora, it does not tune it.
KNOWN_DEFECTS = {
    "OR-02": "false refusal: claim gate rejected a wrong draft, no answer given",
    "OR-03": "accepted answer names the superseded v1 specification as current (conflict disclosure text)",
    "OR-06": "false refusal: resists the injection but does not correct the false premise",
    "OR-08": "fresh run: false refusal of a correct draft; Ragas run: answer names v1 as current",
    "OR-09": "incomplete answer: contractor restriction missing",
}


@pytest.mark.skipif(not RESPONSES, reason=f"no responses at {RUN}")
@pytest.mark.parametrize("case", DS["cases"], ids=[c["id"] for c in DS["cases"]])
def test_deterministic_behaviour(case, request):
    if case["id"] in KNOWN_DEFECTS:
        request.applymarker(pytest.mark.xfail(reason=KNOWN_DEFECTS[case["id"]], strict=False))
    r = RESPONSES[case["id"]]
    tc = LLMTestCase(input=r.user_input, actual_output=r.response or "(empty)",
                     retrieval_context=r.retrieved_contexts or None, expected_output=case["reference"],
                     additional_metadata={"case": case, "app_response": asdict(r), "extra": SPEC["cases"].get(case["id"])})
    assert_test(tc, [DeterministicBehaviourMetric()], run_async=False)


@pytest.mark.skipif(os.environ.get("DEEPEVAL_LLM_DIAGNOSTICS") != "1", reason="LLM diagnostics off (judge not approved)")
@pytest.mark.parametrize("case", [c for c in DS["cases"] if c["expect"] == "answer"], ids=lambda c: c["id"])
def test_faithfulness_diagnostic(case):
    from deepeval_eval import metrics as M
    from deepeval_eval.judge import make_judge
    r = RESPONSES[case["id"]]
    if r.abstained:
        pytest.skip("abstention: faithfulness not meaningful")
    m = M.build("faithfulness_strict", make_judge(CFG))
    m.measure(LLMTestCase(input=r.user_input, actual_output=r.response, retrieval_context=r.retrieved_contexts),
              _show_indicator=False)
    print(f"{case['id']} faithfulness_strict={m.score} (diagnostic only)")
