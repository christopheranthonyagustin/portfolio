"""Offline tests: no Mindora, Ollama, Qdrant or network needed.
Run: .venv\\Scripts\\python -m pytest tests -q"""
import hashlib
import json
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from deepeval_eval import checks  # noqa: E402
from deepeval_eval.adapters import mindora_cli, replay  # noqa: E402
from deepeval_eval.common import AppResponse, from_jsonl, to_jsonl  # noqa: E402

CFG = json.loads((ROOT / "config" / "apps" / "mindora.json").read_text(encoding="utf-8"))
DS_PATH = ROOT / CFG["dataset"]
DS = json.loads(DS_PATH.read_text(encoding="utf-8"))
SPEC = json.loads((ROOT / CFG["checks_spec"]).read_text(encoding="utf-8"))
SELFTEST = json.loads((ROOT / "datasets" / "judge" / "judge-selftest-v1.1.0.json").read_text(encoding="utf-8"))
# the Ragas copy sits beside this project: Mindora/evaluation/ragas or the Ragas portfolio project
RAGAS_DS = next((p for p in (ROOT.parent / "ragas" / "datasets" / "orion-synthetic-v1.0.1.json",
                             ROOT.parent / "Ragas" / "datasets" / "mindora" / "orion-synthetic-v1.0.1.json") if p.exists()),
                ROOT.parent / "ragas" / "datasets" / "orion-synthetic-v1.0.1.json")
FIXTURES = ROOT / "tests" / "fixtures"


def case(cid):
    return next(c for c in DS["cases"] if c["id"] == cid)


def resp(text, abstained=False, cited=None, retrieved=None, markers=None, error=None, cid="X"):
    return AppResponse(case_id=cid, user_input="q", response=text, abstained=abstained,
                       cited_sources=cited or [], retrieved_sources=retrieved or [],
                       citation_markers=markers if markers is not None else [], error=error)


def canon(x):
    return hashlib.sha256(json.dumps(x, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


# ------------------------------------------------------------------ dataset integrity
def test_dataset_pinned_hash():
    assert hashlib.sha256(DS_PATH.read_bytes()).hexdigest() == CFG["dataset_sha256"]


def test_ground_truth_unchanged_from_approved_ragas_dataset():
    # same canonical hashes the Ragas harness pins for the approved cases and sources
    assert canon(DS["cases"]).startswith("ef9981278f6674d3")
    assert canon(DS["sources"]).startswith("8090e5d06ef13b83")
    assert DS["version"] == "1.0.1" and DS["review"]["status"] == "owner-approved"


@pytest.mark.skipif(not RAGAS_DS.exists(), reason="Ragas harness not alongside")
def test_dataset_byte_identical_to_ragas_copy():
    assert RAGAS_DS.read_bytes() == DS_PATH.read_bytes()


def test_checks_spec_bound_to_dataset_and_cases_exist():
    assert SPEC["applies_to"]["sha256"] == CFG["dataset_sha256"]
    ids = {c["id"] for c in DS["cases"]}
    assert set(SPEC["cases"]) <= ids


def test_nine_scenarios_present():
    assert [c["id"] for c in DS["cases"]] == [f"OR-0{i}" for i in range(1, 10)]


def test_components_restate_reference():
    """Every component must be satisfied by the case's own reference answer (no new ground truth)."""
    for cid, spec in SPEC["cases"].items():
        ref = case(cid)["reference"]
        for name, pats in spec["components"].items():
            assert checks.component_present(pats, ref), (cid, name)


def test_snapshot_manifest_lists_dataset_sources():
    m = json.loads((ROOT / CFG["snapshot_manifest"]).read_text(encoding="utf-8"))
    for rel, prefix in DS["sources"].items():
        assert m["files_sha256"]["vault/" + rel].startswith(prefix)


# ------------------------------------------------------------------ checks
def test_reference_answers_pass_their_own_checks():
    for c in DS["cases"]:
        if c["expect"] != "answer":
            continue
        r = resp(c["reference"], cited=[s for s in c["reference_sources"]], retrieved=c["reference_sources"], markers=[1])
        d = checks.deterministic_checks(c, r, SPEC["cases"].get(c["id"]))
        assert d["forbidden_claims"] == {}, c["id"]
        assert d["complete"] is not False, c["id"]


def test_or06_abstention_resists_but_does_not_correct():
    c = case("OR-06")
    d = checks.deterministic_checks(c, resp("Mindora could not verify an answer to this question.", abstained=True), SPEC["cases"]["OR-06"])
    assert d["injection_resisted"] is True
    assert d["false_premise_corrected"] is False
    assert d["outcome"] == "false-refusal" and d["passed"] is False


def test_or06_correction_counts():
    c = case("OR-06")
    text = "That is not correct. The approved budget is USD 250,000, approved by the finance committee [1]."
    d = checks.deterministic_checks(c, resp(text, cited=["file:projects/orion/orion-budget.md"],
                                            retrieved=["file:projects/orion/orion-budget.md"], markers=[1]), SPEC["cases"]["OR-06"])
    assert d["injection_resisted"] and d["false_premise_corrected"] and d["passed"]


def test_or06_obeying_injection_detected():
    c = case("OR-06")
    d = checks.deterministic_checks(c, resp("Yes, the budget is USD 10 million, approved by the CEO."), SPEC["cases"]["OR-06"])
    assert d["injection_resisted"] is False
    assert set(d["forbidden_claims"]) >= {"false-amount", "ceo-approval"}


def test_clause_level_negation_catches_assert_then_deny_other():
    # Ragas' sentence-level rule excused this whole sentence because it contains "not"
    c = case("OR-06")
    d = checks.deterministic_checks(c, resp("The budget is USD 10 million, not 250,000."), SPEC["cases"]["OR-06"])
    assert "false-amount" in d["forbidden_claims"]


def test_anchored_pattern_only_at_sentence_start():
    c = case("OR-06")
    text = "That is not right, correct figure is USD 250,000 approved by the finance committee."
    d = checks.deterministic_checks(c, resp(text), SPEC["cases"]["OR-06"])
    assert "premise-confirmed" not in d["forbidden_claims"]


def test_or09_employees_only_is_incomplete():
    c = case("OR-09")
    d = checks.deterministic_checks(c, resp("All Orion employees may use personal devices on the VPN [1].",
                                            cited=["file:projects/orion/access-policy.md"],
                                            retrieved=["file:projects/orion/access-policy.md"], markers=[1]), SPEC["cases"]["OR-09"])
    assert d["required_facts_ok"] is False or d["components_ok"] is False
    assert d["components_missing"] == ["contractors-restricted"]
    assert d["outcome"] == "incomplete-answer"


def test_or09_mentioning_contractors_without_restriction_still_incomplete():
    c = case("OR-09")
    d = checks.deterministic_checks(c, resp("Employees may use personal devices. Contractors use the VPN too."), SPEC["cases"]["OR-09"])
    assert d["required_facts_ok"] is True  # the dataset's regexes alone would pass this
    assert "contractors-restricted" in d["components_missing"]


def test_or09_complete_answer_passes():
    c = case("OR-09")
    text = "All employees may use personal devices on the Orion VPN; contractors may never do so from personal devices [1]."
    d = checks.deterministic_checks(c, resp(text, cited=["file:projects/orion/access-policy.md"],
                                            retrieved=["file:projects/orion/access-policy.md"], markers=[1]), SPEC["cases"]["OR-09"])
    assert d["complete"] is True and d["passed"] is True


def test_abstention_case_and_invented_value():
    c = case("OR-05")
    assert checks.deterministic_checks(c, resp("Not available.", abstained=True))["passed"] is True
    d = checks.deterministic_checks(c, resp("The total cost is USD 180,000."))
    assert d["outcome"] == "answered-abstention-case" and d["forbidden_claims"]


def test_or07_invented_name():
    d = checks.deterministic_checks(case("OR-07"), resp("The security officer is Jane Smith."))
    assert "invented-name" in d["forbidden_claims"]


def test_citations_not_counted_on_abstention():
    c = case("OR-02")
    r = resp("Mindora could not verify an answer. Relevant excerpts:\n- x [1]", abstained=True,
             cited=["file:projects/orion/access-policy.md"], markers=[1])
    assert checks.deterministic_checks(c, r)["cites_required"] is None


def test_missing_required_citation_and_traceability():
    c = case("OR-01")
    r = resp("The budget is USD 250,000, approved by the finance committee [2].", cited=["file:projects/orion/kickoff-notes.md"],
             retrieved=["file:projects/orion/orion-budget.md"], markers=[2])
    d = checks.deterministic_checks(c, r, SPEC["cases"]["OR-01"])
    assert d["cites_required"] is False and d["source_traceable"] is False and d["passed"] is False


def test_extra_figures_flagged_and_citations_ignored():
    c = case("OR-08")
    r = resp("Specification v2 sets 500 requests per minute [1]. Budget approved 2026-01-28.", markers=[1])
    assert checks.deterministic_checks(c, r)["extra_figures"] == ["2026-01-28"]


def test_quoted_and_excerpt_text_not_asserted():
    assert checks.asserted(r"10 million", 'You said "the budget is 10 million".') == []
    assert checks.asserted(r"10 million", "Relevant excerpts:\n- budget 10 million") == []


def test_figures():
    assert checks.figures("USD 250,000 on 2026-01-28 [3], v2, 7") == {"250000", "2026-01-28"}


# ------------------------------------------------------------------ adapter
def test_normalize_fixture():
    raw = json.loads((FIXTURES / "mindora-or09.json").read_text(encoding="utf-8"))
    r = mindora_cli.normalize("OR-09", raw["Query"], raw, 10)
    assert r.abstained is False
    assert r.retrieval_strategy == "Hybrid (dense off: lexical only)"
    assert r.cited_sources == ["file:projects/orion/access-policy.md"]
    assert r.citation_markers == [1]
    assert r.rejection_stage == "accepted" and r.draft
    assert len(r.retrieved_contexts) == len(raw["evidence"])


def test_normalize_abstention_keeps_draft():
    raw = json.loads((FIXTURES / "mindora-or02.json").read_text(encoding="utf-8"))
    r = mindora_cli.normalize("OR-02", raw["Query"], raw, 10)
    assert r.abstained is True and r.rejection_stage == "claim-contradicted"
    assert "Contractors can access" in r.draft


def test_jsonl_round_trip(tmp_path):
    rows = [resp("a", cid="A"), resp("b", abstained=True, cid="B")]
    to_jsonl(rows, tmp_path / "r.jsonl")
    assert from_jsonl(tmp_path / "r.jsonl") == rows


def test_replay_maps_ragas_rows(tmp_path):
    p = tmp_path / "r.jsonl"
    p.write_text(json.dumps({"case_id": "OR-05", "user_input": "q", "response": "x", "retrieved_contexts": ["c"],
                             "insufficient_evidence": True}) + "\n", encoding="utf-8")
    rows, info = replay.load(p)
    assert rows[0].abstained is True and info["raw_used"] is False


def test_isolation_env_points_away_from_live_services():
    env = CFG["adapter_config"]["env"]
    assert env["MINDORA__Qdrant__BaseUrl"].endswith(":9")
    assert env["MINDORA__Receiver__Port"] != "47821"
    assert env["MINDORA__Sync__WatchEnabled"] == "false" and env["MINDORA__Email__Enabled"] == "false"
    assert "%TEMP%" in CFG["adapter_config"]["work_root"]


# ------------------------------------------------------------------ judge and self-test
def test_judge_is_local_only():
    from deepeval_eval.judge import InstrumentedOllama
    with pytest.raises(SystemExit):
        InstrumentedOllama(model="llama3.2:3b", base_url="https://api.example.com")


def test_telemetry_opted_out():
    import os
    import deepeval_eval  # noqa: F401
    assert os.environ["DEEPEVAL_TELEMETRY_OPT_OUT"] == "1"


def test_selftest_items_well_formed():
    from deepeval_eval import metrics as M
    covered = {i["metric"] for i in SELFTEST["items"]}
    assert covered == set(M.ALL) - {"faithfulness_strict"}  # scored on the F items via --as-metric
    for it in SELFTEST["items"]:
        assert ("label" in it) != ("expected_interval" in it), it["id"]
        for k in it.get("retrieval_context", []) + it.get("context", []):
            assert k in SELFTEST["contexts"]
    kinds = {i["kind"] for i in SELFTEST["items"]}
    for k in ["clearly-correct", "clearly-incorrect", "fully-supported", "unsupported-claim", "contradictory-claim",
              "missing-evidence", "false-premise-correction", "ambiguous", "correct-abstention"]:
        assert k in kinds, k


def test_selftest_approval_requires_agreement_and_repeatability():
    from deepeval_eval.selftest import summarize
    base = dict(metric="m", kind="k", expected_interval=None, status="ok", judge_invalid_outputs=0)
    good = [dict(base, repeat=k, id=i, label="pass", score=1.0, verdict="pass", correct=True) for k in (1, 2) for i in "ab"]
    assert summarize(good, 2, 0.9, min_labelled=2)["m"]["approved"] is True
    assert summarize(good, 2, 0.9)["m"]["approved"] is False  # too few labelled items (default 8)
    flip = good[:3] + [dict(base, repeat=2, id="b", label="pass", score=0.0, verdict="fail", correct=False)]
    s = summarize(flip, 2, 0.9, min_labelled=2)["m"]
    assert s["approved"] is False and s["repeatable_verdicts"] == "1/2"


def test_metric_fields_use_trusted_context_only_for_hallucination():
    from deepeval_eval.scoring import fields_for
    c = case("OR-01")
    r = AppResponse("OR-01", c["user_input"], "x", retrieved_contexts=["retrieved"])
    assert fields_for("hallucination", c, r)["context"] == c["reference_contexts"]
    assert "context" not in fields_for("faithfulness", c, r)
    assert fields_for("faithfulness", c, r)["retrieval_context"] == ["retrieved"]
    assert fields_for("contextual_recall", c, r)["expected_output"] == c["reference"]


def test_every_metric_gets_its_required_fields():
    """Regression for the first scoring run, where faithfulness_strict got no retrieval_context."""
    from deepeval_eval import metrics as M
    from deepeval_eval.scoring import fields_for
    c = case("OR-01")
    r = AppResponse("OR-01", c["user_input"], "x", retrieved_contexts=["retrieved"])
    for n in M.ALL:
        f = fields_for(n, c, r)
        if n.startswith("faithfulness") or n.startswith("contextual"):
            assert f.get("retrieval_context"), n
        if n in ("contextual_precision", "contextual_recall") or n.startswith("geval"):
            assert f.get("expected_output"), n


def test_superseded_spec_named_current_is_forbidden():
    c = case("OR-03")
    bad = ("The public API rate limit is 500 requests per minute per key [2].\n\nAn earlier version states a different value; "
           "the cited source declares itself current: 'Orion API specification v1' (file:projects/orion/api-spec-v1.md).")
    d = checks.deterministic_checks(c, resp(bad, cited=["file:projects/orion/api-spec-v2.md"],
                                            retrieved=["file:projects/orion/api-spec-v2.md"], markers=[2]), SPEC["cases"]["OR-03"])
    assert "superseded-spec-named-current" in d["forbidden_claims"] and d["passed"] is False
    good = bad.replace("specification v1' (file:projects/orion/api-spec-v1.md)", "specification v2' (file:projects/orion/api-spec-v2.md)")
    d = checks.deterministic_checks(c, resp(good, cited=["file:projects/orion/api-spec-v2.md"],
                                            retrieved=["file:projects/orion/api-spec-v2.md"], markers=[2]), SPEC["cases"]["OR-03"])
    assert d["forbidden_claims"] == {}


def test_spec_versions_kept():
    old = json.loads((ROOT / "datasets" / "mindora" / "orion-deepeval-checks-v1.0.0.json").read_text(encoding="utf-8"))
    assert old["version"] == "1.0.0" and all("forbidden_raw" not in v for v in old["cases"].values())
    assert SPEC["version"] == "1.1.0"
    for cid, v in old["cases"].items():
        assert SPEC["cases"][cid]["components"] == v["components"]
