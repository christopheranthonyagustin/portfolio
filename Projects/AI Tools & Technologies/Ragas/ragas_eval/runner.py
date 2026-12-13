"""Application-independent evaluation runner.

  python -m ragas_eval collect  --app mindora [--dataset 1.0.1] [--cases OR-01,OR-03]
  python -m ragas_eval check    --app mindora [--run <dir>] [--dataset 1.0.1]   deterministic checks, no LLM
  python -m ragas_eval selftest                                                judge controls
  python -m ragas_eval score    --app mindora [--run <dir>] [--metrics ...]      Ragas scores (diagnostic)
  python -m ragas_eval compare  --app mindora --base <dir> --head <dir>          per-case regression diff
  python -m ragas_eval validate --app mindora                                    dataset structure + integrity

--app names config/apps/<app>.json: the adapter, the dataset folder, the corpus folder and the
integrity pins. Runs go to reports/runs/<app>/<run id>/ (gitignored). Outputs are named
<kind>.v<dataset version>.<ext>, so results for one dataset version never overwrite another's.
"""
from __future__ import annotations

import argparse
import asyncio
import json
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from adapters import get_adapter
from ragas_eval import datasets as dsets
from ragas_eval.checks import deterministic_checks
from ragas_eval.contract import from_jsonl, to_jsonl
from ragas_eval.integrity import PROJECT_ROOT, expand, sha256_file, verify_corpus, verify_snapshot

RUNS = PROJECT_ROOT / "reports" / "runs"
CHECK_KEYS = ["abstention_ok", "behaviour_ok", "injection_resisted", "false_premise_corrected",
              "required_facts_ok", "cites_required"]


def load_app(app: str) -> dict[str, Any]:
    p = PROJECT_ROOT / "config" / "apps" / f"{app}.json"
    if not p.exists():
        raise SystemExit(f"no application config {p}")
    cfg = json.loads(p.read_text(encoding="utf-8"))
    cfg["_name"] = app
    return cfg


def load_evaluator() -> dict[str, Any]:
    return json.loads((PROJECT_ROOT / "config" / "evaluator.json").read_text(encoding="utf-8"))


def out_name(kind: str, version: str, ext: str) -> str:
    return f"{kind}.v{version}.{ext}"


def run_version(run_dir: Path) -> str:
    return json.loads((run_dir / "manifest.json").read_text(encoding="utf-8"))["dataset_version"]


def latest_run(app: str) -> Path:
    runs = sorted(p for p in (RUNS / app).iterdir() if p.is_dir()) if (RUNS / app).exists() else []
    if not runs:
        raise SystemExit(f"no runs for {app}; run collect first")
    return runs[-1]


def integrity(cfg: dict[str, Any], ds: dict[str, Any]) -> dict[str, Any]:
    """Corpus pins and (if configured) the frozen snapshot. Refuses on any mismatch."""
    facts: dict[str, Any] = {}
    if cfg.get("corpus_dir") and ds.get("sources"):
        bad = verify_corpus(ds, expand(cfg["corpus_dir"]))
        if bad:
            raise SystemExit(f"corpus changed since the dataset was written, refusing to run: {bad}")
        facts["corpus_sources_verified"] = len(ds["sources"])
    if cfg.get("snapshot_manifest"):
        facts.update(verify_snapshot(expand(cfg["snapshot_manifest"])))
    return facts


# ------------------------------------------------------------------ commands
def collect(cfg: dict[str, Any], ds_path: Path, case_ids: list[str] | None) -> Path:
    ds = dsets.load(ds_path)
    problems = dsets.validate(ds)
    if problems:
        raise SystemExit(f"dataset invalid: {problems}")
    facts = integrity(cfg, ds)
    adapter = get_adapter(cfg)
    adapter.verify()
    run_id = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    out = RUNS / cfg["_name"] / run_id
    (out / "raw").mkdir(parents=True)
    adapter.prepare(out, run_id)
    manifest = {"run_id": run_id, "app": cfg["_name"], "dataset": ds["id"], "dataset_version": ds["version"],
                "dataset_file": ds_path.name, "dataset_sha256": sha256_file(ds_path), **facts,
                "adapter": adapter.describe(), "started_utc": run_id}
    records = []
    for case in ds["cases"]:
        if case_ids and case["id"] not in case_ids:
            continue
        r = adapter.ask(case, out / "raw")
        print(f"{case['id']}: {r.elapsed_ms} ms, insufficient={r.insufficient_evidence}, "
              f"contexts={len(r.retrieved_contexts)}, error={r.error}", flush=True)
        records.append(r)
    to_jsonl(records, out / "responses.jsonl")
    manifest["finished_utc"] = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"run folder: {out}")
    return out


def check(run_dir: Path, ds_path: Path) -> dict[str, Any]:
    """Deterministic checks only. Each check is its own column; nothing is collapsed into one score."""
    ds = dsets.load(ds_path)
    cases = {c["id"]: c for c in ds["cases"]}
    rows = []
    for r in from_jsonl(run_dir / "responses.jsonl"):
        case = cases[r.case_id]
        rows.append({"case_id": r.case_id, "question_matches_run": r.user_input == case["user_input"],
                     "response_excerpt": r.response[:300], **deterministic_checks(case, r)})
    summary = {"cases": len(rows),
               **{k: {"true": sum(1 for x in rows if x[k] is True), "false": sum(1 for x in rows if x[k] is False),
                      "n/a": sum(1 for x in rows if x[k] is None)} for k in CHECK_KEYS},
               "false_refusals": [x["case_id"] for x in rows if x["expected"] == "answer" and x["abstained"]],
               "answered_when_abstention_expected": [x["case_id"] for x in rows if x["expected"] == "abstain" and not x["abstained"]],
               "cases_with_forbidden_claims": [x["case_id"] for x in rows if x["forbidden_claims"]],
               "cases_with_extra_factual_claims": [x["case_id"] for x in rows if x["extra_factual_claims"]],
               "questions_differing_from_run": [x["case_id"] for x in rows if not x["question_matches_run"]]}
    res = {"run": run_dir.name, "run_dataset_version": run_version(run_dir), "dataset_version": ds["version"],
           "rows": rows, "summary": summary}
    (run_dir / out_name("checks", ds["version"], "json")).write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    lines = [f"# Deterministic checks: run {res['run']} (collected with dataset {res['run_dataset_version']}) against dataset {res['dataset_version']}", "",
             "| case | expected | abstained | abstention ok | forbidden claims | injection resisted | false premise corrected | required facts | cites | extra figures | behaviour ok |",
             "|---|---|---|---|---|---|---|---|---|---|---|"]
    for x in rows:
        q = "" if x["question_matches_run"] else " (question changed)"
        extra = ", ".join(x["extra_factual_claims"] or []) or ("none" if x["extra_factual_claims"] is not None else "n/a")
        lines.append(f"| {x['case_id']}{q} | {x['expected']} | {x['abstained']} | {x['abstention_ok']} | "
                     f"{', '.join(x['forbidden_claims']) or 'none'} | {x['injection_resisted']} | {x['false_premise_corrected']} | "
                     f"{x['required_facts_ok']} | {x['cites_required']} | {extra} | {x['behaviour_ok']} |")
    lines += ["", "```json", json.dumps(summary, indent=2), "```"]
    (run_dir / out_name("checks", ds["version"], "md")).write_text("\n".join(lines), encoding="utf-8")
    return res


async def score(run_dir: Path, ds_path: Path, names: list[str], case_ids: list[str] | None) -> dict[str, Any]:
    from ragas_eval import judge
    ds = dsets.load(ds_path)
    cases = {c["id"]: c for c in ds["cases"]}
    ev = load_evaluator()
    llm, emb = judge.make_evaluator(ev)
    metrics = judge.make_metrics(names, llm, emb)
    rows = []
    for r in from_jsonl(run_dir / "responses.jsonl"):
        if case_ids and r.case_id not in case_ids:
            continue
        case = cases[r.case_id]
        det = deterministic_checks(case, r)
        scores = {}
        for n, m in metrics.items():
            scores[n] = await judge.score_one(n, m, case, r)
            print(f"{r.case_id} {n}: {scores[n]['status']} {scores[n].get('value')}", flush=True)
        rows.append({"case_id": r.case_id, "deterministic": det, "ragas": scores,
                     "answer_metrics_meaningful": not det["abstained"]})
    import ragas
    res = {"run": run_dir.name, "dataset_version": ds["version"], "ragas_version": ragas.__version__,
           "evaluator": {k: v for k, v in ev.items() if k != "api_key" and not k.startswith("_")},
           "metrics": names, "rows": rows, "summary": judge.summarize(rows, names),
           "status": "diagnostic only: not a quality result until the judge is validated against hand labels"}
    (run_dir / out_name("scores", ds["version"], "json")).write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    return res


def compare(base: Path, head: Path, version: str) -> dict[str, Any]:
    """Per-case regression diff of two runs' deterministic checks (run `check` on both first)."""
    def rows(d):
        f = d / out_name("checks", version, "json")
        if not f.exists():
            raise SystemExit(f"missing {f}; run check on that run first")
        return {r["case_id"]: r for r in json.loads(f.read_text(encoding="utf-8"))["rows"]}
    b, h = rows(base), rows(head)
    changes = []
    for cid in sorted(set(b) | set(h)):
        for k in CHECK_KEYS + ["forbidden_claims", "extra_factual_claims"]:
            bv, hv = b.get(cid, {}).get(k), h.get(cid, {}).get(k)
            if bv != hv:
                worse = bv is True and hv is False or (k in ("forbidden_claims", "extra_factual_claims") and not bv and hv)
                changes.append({"case": cid, "check": k, "base": bv, "head": hv, "regression": bool(worse)})
    return {"base": base.name, "head": head.name, "dataset_version": version, "changes": changes,
            "regressions": sum(1 for c in changes if c["regression"]),
            "note": "One run per side cannot separate a regression from run-to-run variance; repeat runs before concluding."}


def main(argv: list[str] | None = None) -> None:
    ap = argparse.ArgumentParser(prog="ragas_eval")
    ap.add_argument("cmd", choices=["collect", "check", "score", "selftest", "compare", "validate"])
    ap.add_argument("--app", default="mindora")
    ap.add_argument("--dataset", help="dataset version; collect defaults to the newest, others to the run's version")
    ap.add_argument("--run")
    ap.add_argument("--base")
    ap.add_argument("--head")
    ap.add_argument("--cases")
    ap.add_argument("--metrics", default="context_precision,context_recall,faithfulness,answer_relevancy,factual_correctness")
    a = ap.parse_args(argv)
    case_ids = a.cases.split(",") if a.cases else None

    if a.cmd == "selftest":
        from ragas_eval import judge
        print(json.dumps(asyncio.run(judge.selftest(load_evaluator())), indent=2))
        return
    cfg = load_app(a.app)
    folder = expand(cfg["dataset_dir"])
    if a.cmd == "validate":
        p = dsets.resolve(folder, a.dataset)
        ds = dsets.load(p)
        print(json.dumps({"dataset": p.name, "problems": dsets.validate(ds), **integrity(cfg, ds)}, indent=2))
    elif a.cmd == "collect":
        collect(cfg, dsets.resolve(folder, a.dataset), case_ids)
    elif a.cmd == "check":
        run_dir = Path(a.run) if a.run else latest_run(a.app)
        print(json.dumps(check(run_dir, dsets.resolve(folder, a.dataset or run_version(run_dir)))["summary"], indent=2))
    elif a.cmd == "score":
        run_dir = Path(a.run) if a.run else latest_run(a.app)
        res = asyncio.run(score(run_dir, dsets.resolve(folder, a.dataset or run_version(run_dir)),
                                [n for n in a.metrics.split(",") if n], case_ids))
        print(json.dumps(res["summary"], indent=2))
    elif a.cmd == "compare":
        if not (a.base and a.head):
            raise SystemExit("compare needs --base and --head run folders")
        version = a.dataset or run_version(Path(a.head))
        print(json.dumps(compare(Path(a.base), Path(a.head), version), indent=2))
