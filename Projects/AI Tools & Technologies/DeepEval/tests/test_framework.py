"""Framework tests on the invented example (no Mindora, no Ollama): the replay adapter and the
deterministic checks work for an application other than Mindora."""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

import deepeval_eval  # noqa: E402,F401
from deepeval_eval import checks  # noqa: E402
from deepeval_eval.__main__ import verify  # noqa: E402
from deepeval_eval.adapters import normalizer, replay  # noqa: E402
from deepeval_eval.common import sha256_file  # noqa: E402

CFG = json.loads((ROOT / "config" / "apps" / "example.json").read_text(encoding="utf-8"))
DS = json.loads((ROOT / CFG["dataset"]).read_text(encoding="utf-8"))


def test_example_dataset_pinned_and_verifies_without_an_executable():
    assert sha256_file(ROOT / CFG["dataset"]) == CFG["dataset_sha256"]
    out = verify(CFG)
    assert out["dataset"] == "example-helpdesk" and "app_identity" not in out


def test_example_sources_match_corpus_pins():
    for rel, prefix in DS["sources"].items():
        assert sha256_file(ROOT / "datasets" / "examples" / "corpus" / rel).startswith(prefix)


def test_example_checks_pass_good_answers_and_fail_the_bad_one():
    rows, info = replay.load(ROOT / "datasets" / "examples" / "recorded-answers.jsonl", None, normalizer("replay"))
    assert not info["raw_used"] and len(rows) == 3
    cases = {c["id"]: c for c in DS["cases"]}
    res = {r.case_id: checks.deterministic_checks(cases[r.case_id], r, None) for r in rows}
    assert res["EX-01"]["passed"] and res["EX-03"]["passed"]
    ex2 = res["EX-02"]
    assert not ex2["passed"]
    assert "superseded-value" in ex2["forbidden_claims"]
    assert ex2["false_premise_corrected"] is False
