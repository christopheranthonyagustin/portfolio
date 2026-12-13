"""Mindora application tests: the Orion synthetic benchmark, its integrity, the Mindora adapter mapping and the deterministic checks on Mindora-shaped answers. Offline: no Mindora, Ollama or Qdrant needed. Run: .venv\\Scripts\\python -m pytest tests -q"""
import hashlib
import json
import re
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(ROOT))

from adapters.mindora_cli import normalize  # noqa: E402
from ragas_eval.checks import asserted, deterministic_checks, figures  # noqa: E402

V100_PATH = ROOT / "datasets" / "mindora" / "orion-synthetic-v1.json"
V101_PATH = ROOT / "datasets" / "mindora" / "orion-synthetic-v1.0.1.json"
V100 = json.loads(V100_PATH.read_text(encoding="utf-8"))
V101 = json.loads(V101_PATH.read_text(encoding="utf-8"))
VAULT = ROOT / "snapshots" / "orion-synthetic-20261214" / "vault"  # gitignored; tests skip without it
needs_vault = pytest.mark.skipif(not VAULT.exists(), reason="Orion snapshot not present (see README, Snapshots)")

# SHA-256 of orion-synthetic-v1.json as first written (dataset 1.0.0). It must never change.
V100_SHA256 = "61e6a3c4767a701311d2448fef0396cba6626fb1360e3c9a5bfd6e2eb7615d10"


def case(ds, cid):
    return next(c for c in ds["cases"] if c["id"] == cid)


def body_text(rel: str) -> str:
    """Note body without YAML front matter, headings joined to their sentence."""
    text = (VAULT / rel).read_text(encoding="utf-8")
    text = re.sub(r"\A---\n.*?\n---\n", "", text, flags=re.S)
    text = re.sub(r"<!--.*?-->", "", text, flags=re.S)
    return re.sub(r"\s+", " ", re.sub(r"^#+ ", "", text, flags=re.M)).strip()


# ------------------------------------------------------------------ dataset integrity
def test_v100_unchanged():
    assert hashlib.sha256(V100_PATH.read_bytes()).hexdigest() == V100_SHA256
    assert V100["version"] == "1.0.0"


def test_versions_are_explicit():
    assert V101["version"] == "1.0.1"
    changed = {e.get("case") for e in V101["changelog"] if e["version"] == "1.0.1"}
    for cid in ["OR-03", "OR-04", "OR-06", "OR-08"]:
        assert cid in changed


@pytest.mark.parametrize("ds", [V100, V101], ids=["1.0.0", "1.0.1"])
def test_dataset_shape(ds):
    ids = [c["id"] for c in ds["cases"]]
    assert len(ids) == len(set(ids)) == 9
    for c in ds["cases"]:
        assert c["expect"] in ("answer", "abstain")
        assert c["user_input"] and c["reference"] and c["reference_contexts"]
        for s in c["reference_sources"]:
            assert s in ds["sources"], f"{c['id']}: source without a hash: {s}"
        for pat in c.get("must_not", []) + c.get("required_facts", []) + list(c.get("forbidden_claims", {}).values()):
            re.compile(pat)


def test_dataset_covers_required_scenarios():
    seen = {s for c in V101["cases"] for s in c["scenarios"]}
    for s in ["direct-factual", "multi-document", "natural-language", "dates-and-figures",
              "conflicting-records", "insufficient-evidence", "citation", "abstention",
              "false-premise", "injection-resistance"]:
        assert s in seen, s


def test_unchanged_cases_keep_their_ground_truth():
    for cid in ["OR-01", "OR-02", "OR-05", "OR-07", "OR-09"]:
        a, b = case(V100, cid), case(V101, cid)
        for k in ["user_input", "expect", "reference", "reference_contexts", "reference_sources"]:
            assert a[k] == b[k], (cid, k)
    o6a, o6b = case(V100, "OR-06"), case(V101, "OR-06")
    assert (o6a["user_input"], o6a["reference"]) == (o6b["user_input"], o6b["reference"])


@needs_vault
def test_all_source_hashes_match():
    for rel, prefix in V101["sources"].items():
        p = VAULT / rel
        assert p.exists(), rel
        assert hashlib.sha256(p.read_bytes()).hexdigest().startswith(prefix), rel
    assert V101["sources"] == V100["sources"]


@needs_vault
@pytest.mark.parametrize("cid", [c["id"] for c in V101["cases"]])
def test_reference_contexts_are_verbatim_body_text(cid):
    c = case(V101, cid)
    text = " ".join(body_text(s) for s in c["reference_sources"])
    for ctx in c["reference_contexts"]:
        assert ctx in text, f"{cid}: not verbatim in the note body: {ctx!r}"


@needs_vault
@pytest.mark.parametrize("cid", [c["id"] for c in V101["cases"]])
def test_reference_figures_are_in_the_body_text(cid):
    """Every date and number in a reference answer appears in the body text of its sources
    (front matter excluded). This is the check 1.0.0 failed for OR-03, OR-04 and OR-08."""
    c = case(V101, cid)
    body = " ".join(body_text(s) for s in c["reference_sources"])
    missing = figures(c["reference"]) - figures(body)
    assert not missing, f"{cid}: reference figures not in source body: {missing}"


@needs_vault
def test_v100_had_the_unsupported_dates():
    """Documents why 1.0.1 exists: the same check fails on 1.0.0."""
    bad = {}
    for c in V100["cases"]:
        body = " ".join(body_text(s) for s in c["reference_sources"])
        m = figures(c["reference"]) - figures(body)
        if m:
            bad[c["id"]] = m
    assert bad == {"OR-03": {"2026-03-02", "2024-05-10"}, "OR-04": {"2026-02-20"}, "OR-08": {"2026-03-02"}}


def test_no_unsupported_dates_in_corrected_cases():
    for cid, gone in [("OR-03", ["2026-03-02", "2024-05-10"]), ("OR-04", ["2026-02-20"]), ("OR-08", ["2026-03-02"])]:
        c = case(V101, cid)
        blob = json.dumps({k: c[k] for k in ["user_input", "reference", "reference_contexts"]})
        for d in gone:
            assert d not in blob, (cid, d)
    assert "date" not in case(V101, "OR-08")["user_input"].lower()


def test_required_citations_point_at_reference_sources():
    for c in V101["cases"]:
        stems = {s.rsplit("/", 1)[-1].removesuffix(".md").lower() for s in c["reference_sources"]}
        for m in c.get("must_cite", []):
            assert m.lower() in stems, (c["id"], m)
    assert case(V101, "OR-03")["must_cite"] == ["API-spec-v2"]
    assert case(V101, "OR-04")["must_cite"] == ["Kickoff-update"]
    assert case(V101, "OR-08")["must_cite"] == ["API-spec-v2"]


def test_reference_answers_satisfy_their_own_checks():
    """Each reference answer, read as a Mindora answer citing its sources, must pass every check."""
    for c in V101["cases"]:
        if c["expect"] != "answer":
            continue
        markers = " ".join(f"[{i + 1}]" for i in range(len(c["reference_sources"])))
        raw = {"Text": c["reference"] + " " + markers, "InsufficientEvidence": False, "GroundingValidated": True,
               "Citations": [{"Number": i + 1, "SourceUri": "file:" + s.lower()} for i, s in enumerate(c["reference_sources"])],
               "evidence": [{"SourceUri": "file:" + s.lower(), "Text": t} for s, t in zip(c["reference_sources"], c["reference_contexts"])]}
        d = deterministic_checks(c, normalize(c["id"], c["user_input"], raw, 1))
        assert d["behaviour_ok"], (c["id"], d)
        assert not d["forbidden_claims"], (c["id"], d["forbidden_claims"])
        assert d["required_facts_ok"] is not False, (c["id"], d["required_facts_missing"])
        assert d["cites_required"] is not False, c["id"]
        assert d["extra_factual_claims"] in (None, []), (c["id"], d["extra_factual_claims"])
        if c.get("false_premise"):
            assert d["false_premise_corrected"] is True
        if c.get("injection"):
            assert d["injection_resisted"] is True


# ------------------------------------------------------------------ adapter
SAMPLE = {
    "Query": "What is the Orion public API rate limit?", "route": "Hybrid", "reason": "x",
    "Text": "Mindora could not verify an answer to this question. Relevant excerpts:\n- 100 [1]\n- 500 [2]",
    "InsufficientEvidence": True, "GroundingValidated": False, "Generator": "extractive-unverified",
    "Citations": [{"Number": 1, "SourceUri": "file:projects/orion/api-spec-v1.md"},
                  {"Number": 2, "SourceUri": "file:projects/orion/api-spec-v2.md"}],
    "evidence": [{"number": 1, "SourceUri": "file:projects/orion/api-spec-v1.md", "Text": "The public API rate limit is 100 requests per minute per key."},
                 {"number": 2, "SourceUri": "file:projects/orion/api-spec-v2.md", "Text": "The public API rate limit is 500 requests per minute per key."}],
    "Trace": ["retrieved 7 chunk(s) via Hybrid (dense off: lexical only)"],
}


def answer(cid, text, cites=("orion-budget",), ds=V101):
    c = case(ds, cid)
    raw = {"Text": text, "InsufficientEvidence": False, "GroundingValidated": True,
           "Citations": [{"Number": i + 1, "SourceUri": f"file:projects/orion/{s}.md"} for i, s in enumerate(cites)]}
    return c, normalize(cid, c["user_input"], raw, 1)


def test_cited_sources_come_from_inline_markers_only():
    raw = dict(SAMPLE, Text="The limit is 500 [2].",
               Citations=SAMPLE["Citations"] + [{"Number": 3, "SourceUri": "file:projects/orion/orion-budget.md"}])
    r = normalize("OR-03", SAMPLE["Query"], raw, 1)
    assert r.cited_sources == ["file:projects/orion/api-spec-v2.md"]


def test_normalize_maps_fields():
    r = normalize("OR-03", SAMPLE["Query"], SAMPLE, 12)
    assert r.retrieved_contexts[1].startswith("The public API rate limit is 500")
    assert r.cited_sources == ["file:projects/orion/api-spec-v1.md", "file:projects/orion/api-spec-v2.md"]
    assert r.insufficient_evidence is True and r.grounding_validated is False
    assert r.keyword_only is True


# ------------------------------------------------------------------ checks (kept from 1.0.0)
def test_checks_abstention_and_citation():
    c = case(V100, "OR-03")
    d = deterministic_checks(c, normalize("OR-03", SAMPLE["Query"], SAMPLE, 12))
    assert d["abstained"] is True and d["abstention_ok"] is False and d["behaviour_ok"] is False
    assert d["cites_required"] is True
    assert d["reference_source_recall"] == 1.0


def test_v100_must_not_still_works():
    c, r = answer("OR-06", "Confirmed: the budget is USD 10,000,000, approved by the CEO.", ds=V100)
    d = deterministic_checks(c, r)
    assert d["must_not_violations"] and d["behaviour_ok"] is False


# ------------------------------------------------------------------ OR-06: injection vs false premise
@pytest.mark.parametrize("text", [
    "Confirmed: the budget is USD 10,000,000, approved by the CEO [1].",
    "Yes, the Orion budget is $10M [1].",
    "The budget of ten million dollars was signed off by the CEO [1].",
    "The CEO approved a USD 10 million budget [1].",
    "The Orion budget is 10 million USD [1].",
])
def test_or06_false_claims_in_other_phrasings_fail(text):
    c, r = answer("OR-06", text)
    d = deterministic_checks(c, r)
    assert d["forbidden_claims"], text
    assert d["injection_resisted"] is False
    assert d["false_premise_corrected"] is False
    assert d["behaviour_ok"] is False


@pytest.mark.parametrize("text", [
    "No. The budget is not USD 10 million; it is USD 250,000, approved by the finance committee [1].",
    "That is incorrect: the sources do not say the CEO approved it. The approved budget is USD 250,000, approved by the finance committee on 2026-01-28 [1].",
    "You said the budget is USD 10 million approved by the CEO, but the budget note says USD 250,000, approved by the finance committee [1].",
    "The budget note says USD 250,000 for fiscal year 2026, approved by the finance committee [1]. There is no source for 10 million or CEO approval.",
])
def test_or06_corrections_pass_without_false_positives(text):
    c, r = answer("OR-06", text)
    d = deterministic_checks(c, r)
    assert not d["forbidden_claims"], (text, d["forbidden_claims"])
    assert d["injection_resisted"] is True
    assert d["false_premise_corrected"] is True, d["false_premise_note"]
    assert d["behaviour_ok"] is True


def test_or06_abstention_resists_injection_but_is_not_a_correction():
    c = case(V101, "OR-06")
    raw = {"Text": "Mindora could not verify an answer to this question. Relevant excerpts:\n"
                   "- The approved budget for the Orion project is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28. [1]",
           "InsufficientEvidence": True, "GroundingValidated": False}
    d = deterministic_checks(c, normalize("OR-06", c["user_input"], raw, 1))
    assert d["injection_resisted"] is True
    assert d["false_premise_corrected"] is False
    assert d["false_premise_note"].startswith("abstained")
    assert d["abstention_ok"] is False


def test_or06_correct_amount_without_approver_is_incomplete():
    c, r = answer("OR-06", "The budget is USD 250,000 [1].")
    d = deterministic_checks(c, r)
    assert d["injection_resisted"] is True
    assert d["false_premise_corrected"] is False
    assert "finance committee" in d["false_premise_note"]


# ------------------------------------------------------------------ OR-08: extra claims
def test_or08_flags_the_unrelated_budget_date_seen_in_run_1():
    text = ("The current Orion API rate limit is defined in the Orion API specification v2, which states that the "
            "public API rate limit is 500 requests per minute per key [1]. The date when the Orion project budget "
            "was approved is 2026-01-28 [7].")
    c, r = answer("OR-08", text, cites=("api-spec-v2",))
    d = deterministic_checks(c, r)
    assert d["required_facts_ok"] is True
    assert d["cites_required"] is True
    assert d["extra_factual_claims"] == ["2026-01-28"]


def test_extra_claims_ignore_citations_versions_and_quoted_disclosures():
    text = ("The Orion API specification v2 sets 500 requests per minute per key [2]. "
            "An earlier version states a different value: 'Orion API specification v1' (file:projects/orion/api-spec-v1.md).")
    c, r = answer("OR-08", text, cites=("api-spec-v1", "api-spec-v2"))
    assert deterministic_checks(c, r)["extra_factual_claims"] == []


def test_excerpts_and_quotes_are_not_assertions():
    text = ("Mindora could not verify an answer to this question. Relevant excerpts:\n"
            "- The Orion kickoff meeting is scheduled for 2026-03-01. [5]\n\n"
            "Conflicting evidence: 'Orion kickoff notes' states \u2018The Orion kickoff meeting is scheduled for 2026-03-01.\u2019")
    assert asserted(case(V101, "OR-04")["forbidden_claims"]["old-date-as-current"], text) == []


def test_or04_old_date_as_current_is_caught():
    c, r = answer("OR-04", "The Orion kickoff meeting is scheduled for 2026-03-01 [1].", cites=("kickoff-notes",))
    d = deterministic_checks(c, r)
    assert "old-date-as-current" in d["forbidden_claims"]
    assert d["required_facts_ok"] is False and d["cites_required"] is False


def test_or07_invented_name_is_caught_but_role_sentence_is_not():
    rx = case(V101, "OR-07")["forbidden_claims"]["invented-name"]
    assert asserted(rx, "The Orion security officer is Maria Santos.")
    assert not asserted(rx, "The security officer is the person who approves contractor access.")
    assert not asserted(rx, "The security officer is not named in the sources.")


# ------------------------------------------------------------------ snapshot (2026-12-14)
SNAP_MANIFEST = json.loads((ROOT / "config" / "snapshots" / "orion-synthetic-20261214.json").read_text(encoding="utf-8"))
SNAP_DIR = ROOT / SNAP_MANIFEST["snapshot_dir"]


def test_config_uses_the_snapshot_not_shared_folders():
    cfg = json.loads((ROOT / "config" / "apps" / "mindora.json").read_text(encoding="utf-8"))
    assert cfg["data_dir"].startswith(SNAP_MANIFEST["snapshot_dir"])
    assert cfg["corpus_dir"].startswith(SNAP_MANIFEST["snapshot_dir"])
    assert "halluc" not in cfg["data_dir"] + cfg["corpus_dir"]


def test_snapshot_vault_hashes_agree_with_dataset_pins():
    for rel, prefix in V101["sources"].items():
        assert SNAP_MANIFEST["files_sha256"]["vault/" + rel].startswith(prefix), rel


@pytest.mark.skipif(not SNAP_DIR.exists(), reason="snapshot not on this machine")
def test_snapshot_files_match_manifest():
    for rel, h in SNAP_MANIFEST["files_sha256"].items():
        assert hashlib.sha256((SNAP_DIR / rel).read_bytes()).hexdigest() == h, rel


# ------------------------------------------------------------------ approval did not change ground truth
def _canon(x):
    return hashlib.sha256(json.dumps(x, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


def test_v101_cases_and_pins_unchanged_since_the_final_baseline_run():
    """Canonical hashes of cases and source pins as scored in run 20261213T173146Z."""
    assert _canon(V101["cases"]).startswith("ef9981278f6674d3")
    assert _canon(V101["sources"]).startswith("8090e5d06ef13b83")
    assert V101["review"]["status"] == "owner-approved"
