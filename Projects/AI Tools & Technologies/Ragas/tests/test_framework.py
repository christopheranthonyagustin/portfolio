"""Core framework tests: contract, dataset versioning and validation, integrity gates, adapter
registry, and the full collect -> check -> compare flow with the replay adapter. Offline."""
import json
import shutil
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from adapters import get_adapter  # noqa: E402
from ragas_eval import datasets as dsets  # noqa: E402
from ragas_eval import runner  # noqa: E402
from ragas_eval.contract import Adapter, EvaluationRecord, from_jsonl, to_jsonl  # noqa: E402
from ragas_eval.integrity import verify_corpus, verify_snapshot  # noqa: E402


@pytest.fixture
def runs_dir(tmp_path, monkeypatch):
    monkeypatch.setattr(runner, "RUNS", tmp_path / "runs")
    return tmp_path / "runs"


def test_record_round_trip(tmp_path):
    r = EvaluationRecord("C1", "q?", response="a", retrieved_contexts=["x"], cited_sources=["s"], metadata={"k": 1})
    to_jsonl([r], tmp_path / "r.jsonl")
    assert from_jsonl(tmp_path / "r.jsonl") == [r]


def test_adapters_satisfy_the_contract():
    for app in ("mindora", "example"):
        a = get_adapter(runner.load_app(app))
        assert isinstance(a, Adapter), app


def test_unknown_adapter_is_refused():
    with pytest.raises(SystemExit):
        get_adapter({"adapter": "nope"})


def test_dataset_versions_resolve_newest_and_explicit():
    folder = ROOT / "datasets" / "mindora"
    assert dsets.resolve(folder, None).name == "orion-synthetic-v1.0.1.json"
    assert dsets.resolve(folder, "1.0.0").name == "orion-synthetic-v1.json"
    with pytest.raises(SystemExit):
        dsets.resolve(folder, "9.9.9")


@pytest.mark.parametrize("path", sorted((ROOT / "datasets").rglob("*.json")), ids=lambda p: p.name)
def test_every_dataset_is_structurally_valid(path):
    assert dsets.validate(dsets.load(path)) == []


def test_validate_reports_problems():
    bad = {"sources": {"a.md": "00"}, "cases": [
        {"id": "X", "user_input": "q", "expect": "maybe", "reference": "r", "reference_sources": ["b.md"], "required_facts": ["("]},
        {"id": "X", "user_input": "", "expect": "answer", "reference": "r"}]}
    problems = " | ".join(dsets.validate(bad))
    for needle in ("duplicate", "expect must be", "without a hash pin", "bad pattern", "missing user_input"):
        assert needle in problems


def test_corpus_pin_mismatch_is_detected(tmp_path):
    ds = dsets.load(ROOT / "datasets" / "examples" / "example-v1.0.0.json")
    corpus = tmp_path / "corpus"
    shutil.copytree(ROOT / "datasets" / "examples" / "corpus", corpus)
    assert verify_corpus(ds, corpus) == []
    (corpus / "policies" / "password-reset.md").write_text("changed", encoding="utf-8")
    assert verify_corpus(ds, corpus) == ["policies/password-reset.md"]


def test_snapshot_gate_refuses_missing_or_extra_files(tmp_path, monkeypatch):
    import ragas_eval.integrity as integ
    monkeypatch.setattr(integ, "PROJECT_ROOT", tmp_path)
    (tmp_path / "snap").mkdir()
    (tmp_path / "snap" / "a.txt").write_text("a", encoding="utf-8")
    import hashlib
    m = {"snapshot_dir": "snap", "files_sha256": {"a.txt": hashlib.sha256(b"a").hexdigest()}}
    (tmp_path / "m.json").write_text(json.dumps(m), encoding="utf-8")
    assert verify_snapshot(tmp_path / "m.json")["snapshot_files_verified"] == 1
    (tmp_path / "snap" / "b.txt").write_text("b", encoding="utf-8")
    with pytest.raises(SystemExit):
        verify_snapshot(tmp_path / "m.json")


def test_replay_example_end_to_end(runs_dir):
    cfg = runner.load_app("example")
    ds_path = dsets.resolve(ROOT / "datasets" / "examples", None)
    run = runner.collect(cfg, ds_path, None)
    manifest = json.loads((run / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["dataset_version"] == "1.0.0" and manifest["corpus_sources_verified"] == 2
    assert manifest["adapter"]["adapter"] == "replay"
    res = runner.check(run, ds_path)
    rows = {r["case_id"]: r for r in res["rows"]}
    assert rows["EX-01"]["behaviour_ok"] and rows["EX-01"]["required_facts_ok"] and rows["EX-01"]["cites_required"]
    assert "superseded-value" in rows["EX-02"]["forbidden_claims"]
    assert rows["EX-02"]["false_premise_corrected"] is False and rows["EX-02"]["behaviour_ok"] is False
    assert rows["EX-03"]["abstention_ok"] is True
    assert res["summary"]["false_refusals"] == []
    assert (run / "checks.v1.0.0.md").exists() and (run / "checks.v1.0.0.json").exists()


def test_compare_flags_regressions(runs_dir):
    cfg = runner.load_app("example")
    ds_path = dsets.resolve(ROOT / "datasets" / "examples", None)
    base = runner.collect(cfg, ds_path, None)
    runner.check(base, ds_path)
    head = base.parent / (base.name + "-head")
    shutil.copytree(base, head)
    rows = from_jsonl(head / "responses.jsonl")
    rows[0].response, rows[0].insufficient_evidence = "", True   # EX-01 becomes a false refusal
    to_jsonl(rows, head / "responses.jsonl")
    runner.check(head, ds_path)
    diff = runner.compare(base, head, "1.0.0")
    assert diff["regressions"] >= 1
    assert any(c["case"] == "EX-01" and c["check"] == "abstention_ok" and c["regression"] for c in diff["changes"])


def test_outputs_are_versioned_and_never_shared_across_versions():
    assert runner.out_name("checks", "1.0.1", "json") == "checks.v1.0.1.json"
    assert runner.out_name("checks", "1.0.0", "json") != runner.out_name("checks", "1.0.1", "json")


def test_mindora_adapter_refuses_a_different_build(tmp_path):
    exe = tmp_path / "mindora.exe"
    exe.write_bytes(b"not the pinned build")
    a = get_adapter({**runner.load_app("mindora"), "mindora_exe": str(exe)})
    with pytest.raises(SystemExit):
        a.verify()


def test_no_machine_secrets_in_configs():
    for p in (ROOT / "config").rglob("*.json"):
        text = p.read_text(encoding="utf-8").lower()
        for needle in ("sk-", "ghp_", "password", "users\\", "users/"):
            assert needle not in text, (p.name, needle)
