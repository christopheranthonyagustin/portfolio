"""Mindora x Ragas evaluation runner.

  python run_eval.py collect  [--cases OR-01,OR-03]   ask Mindora (isolated data copy), save responses
  python run_eval.py score    --run <run_dir> [--metrics faithfulness,...]   Ragas + deterministic checks
  python run_eval.py check    --run <run_dir> [--dataset 1.0.1]   deterministic checks only, no LLM
  (--dataset picks a dataset by version; outputs are named <kind>.v<version>.<ext>, never overwritten
   across versions)
  python run_eval.py selftest  score one hand-written sample to prove the local evaluator works

Outputs go to reports/runs/<run_id>/ (gitignored). Nothing here writes to Mindora's live data.
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import json
import math
import sys
import time
from dataclasses import asdict
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))

from adapters import mindora_cli as mc  # noqa: E402
from checks import deterministic_checks  # noqa: E402

CFG = json.loads((ROOT / "config" / "eval.json").read_text(encoding="utf-8"))
DATASETS = ROOT / "datasets"
RUNS = ROOT / "reports" / "runs"
ALL_METRICS = ["context_precision", "context_recall", "faithfulness", "answer_relevancy", "factual_correctness"]
SELECTED: Path | None = None  # set by main() from --dataset or the run manifest


def dataset_files() -> dict[str, Path]:
    """version -> file, for every dataset file in datasets/."""
    out = {}
    for p in DATASETS.glob("*.json"):
        out[json.loads(p.read_text(encoding="utf-8"))["version"]] = p
    return out


def resolve_dataset(version: str | None) -> Path:
    files = dataset_files()
    if version is None:
        version = max(files, key=lambda v: tuple(int(x) for x in v.split(".")))
    if version not in files:
        raise SystemExit(f"no dataset with version {version}; have {sorted(files)}")
    return files[version]


def load_dataset() -> dict:
    return json.loads((SELECTED or resolve_dataset(None)).read_text(encoding="utf-8"))


def run_dataset_version(run_dir: Path) -> str:
    return json.loads((run_dir / "manifest.json").read_text(encoding="utf-8"))["dataset_version"]


def verify_corpus(ds: dict) -> list[str]:
    vault = mc.expand(CFG["vault_dir"])
    bad = []
    for rel, prefix in ds["sources"].items():
        p = vault / rel
        if not p.exists() or not mc.sha256_file(p).startswith(prefix):
            bad.append(rel)
    return bad


def verify_snapshot() -> dict:
    """Every snapshot file must match the committed manifest."""
    m = json.loads(mc.expand(CFG["snapshot_manifest"]).read_text(encoding="utf-8"))
    base = mc.expand(m["snapshot_dir"])
    bad = [rel for rel, h in m["files_sha256"].items()
           if not (base / rel).exists() or mc.sha256_file(base / rel) != h]
    extra = [str(p.relative_to(base)).replace("\\", "/") for p in base.rglob("*")
             if p.is_file() and str(p.relative_to(base)).replace("\\", "/") not in m["files_sha256"]]
    if bad or extra:
        raise SystemExit(f"snapshot integrity failed, refusing to run: changed/missing={bad} unexpected={extra}")
    return {"snapshot_manifest": CFG["snapshot_manifest"], "snapshot_dir": m["snapshot_dir"],
            "snapshot_files_verified": len(m["files_sha256"])}


def verify_exe() -> str:
    exe = mc.expand(CFG["mindora_exe"])
    h = mc.sha256_file(exe)
    want = CFG.get("mindora_exe_sha256")
    if want and h != want:
        raise SystemExit(f"mindora exe SHA-256 {h} differs from configured {want}, refusing to run")
    return h


# ---------------------------------------------------------------- collect
def collect(case_ids: list[str] | None) -> Path:
    ds = load_dataset()
    bad = verify_corpus(ds)
    if bad:
        raise SystemExit(f"corpus changed since the dataset was written, refusing to run: {bad}")
    snap = verify_snapshot() if CFG.get("snapshot_manifest") else {}
    exe_sha = verify_exe()
    run_id = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    out = RUNS / run_id
    (out / "raw").mkdir(parents=True)
    work = mc.prepare_workdir(CFG, run_id)
    env = mc.mindora_env(CFG, work / "data")
    exe = mc.expand(CFG["mindora_exe"])
    manifest = {
        "run_id": run_id, "dataset": ds["id"], "dataset_version": ds["version"],
        "dataset_file": SELECTED.name if SELECTED else None,
        "dataset_sha256": mc.sha256_file(SELECTED) if SELECTED else None,
        "mindora_exe": str(exe), "mindora_exe_sha256": exe_sha, **snap,
        "evaluator_config": {k: v for k, v in CFG["evaluator"].items() if k != "api_key" and not k.startswith("_")},
        "data_copy": str(work / "data"), "source_data_dir": CFG["source_data_dir"],
        "vault_dir": CFG["vault_dir"], "mindora_env": CFG["mindora_env"],
        "started_utc": run_id,
    }
    results = []
    for case in ds["cases"]:
        if case_ids and case["id"] not in case_ids:
            continue
        r = mc.ask(CFG, env, case["id"], case["user_input"], out / "raw")
        print(f"{case['id']}: {r.elapsed_ms} ms, insufficient={r.insufficient_evidence}, "
              f"grounded={r.grounding_validated}, contexts={len(r.retrieved_contexts)}, error={r.error}", flush=True)
        results.append(r)
    mc.to_jsonl(results, out / "responses.jsonl")
    manifest["finished_utc"] = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"run folder: {out}")
    return out


# ---------------------------------------------------------------- evaluator
def make_evaluator():
    from openai import AsyncOpenAI
    from ragas.embeddings import OpenAIEmbeddings
    from ragas.llms import llm_factory

    ev = CFG["evaluator"]
    client = AsyncOpenAI(base_url=ev["base_url"], api_key=ev["api_key"], timeout=ev["timeout_s"], max_retries=1)
    import instructor
    mode = getattr(instructor.Mode, ev["instructor_mode"]) if ev.get("instructor_mode") else None
    llm = llm_factory(ev["llm_model"], provider="openai", client=client, mode=mode,
                      temperature=ev["temperature"], max_tokens=ev["max_tokens"])
    emb = OpenAIEmbeddings(client=client, model=ev["embedding_model"])
    return llm, emb


def make_metrics(names: list[str], llm, emb) -> dict:
    from ragas.metrics.collections import (AnswerRelevancy, ContextPrecisionWithReference, ContextRecall,
                                           FactualCorrectness, Faithfulness)
    factories = {
        "context_precision": lambda: ContextPrecisionWithReference(llm=llm),
        "context_recall": lambda: ContextRecall(llm=llm),
        "faithfulness": lambda: Faithfulness(llm=llm),
        "answer_relevancy": lambda: AnswerRelevancy(llm=llm, embeddings=emb),
        "factual_correctness": lambda: FactualCorrectness(llm=llm, mode="f1"),
    }
    return {n: factories[n]() for n in names}


async def score_one(name: str, metric, case: dict, r) -> dict:
    kwargs = {
        "context_precision": dict(user_input=case["user_input"], reference=case["reference"], retrieved_contexts=r.retrieved_contexts),
        "context_recall": dict(user_input=case["user_input"], retrieved_contexts=r.retrieved_contexts, reference=case["reference"]),
        "faithfulness": dict(user_input=case["user_input"], response=r.response, retrieved_contexts=r.retrieved_contexts),
        "answer_relevancy": dict(user_input=case["user_input"], response=r.response),
        "factual_correctness": dict(response=r.response, reference=case["reference"]),
    }[name]
    if "retrieved_contexts" in kwargs and not kwargs["retrieved_contexts"]:
        return {"value": None, "status": "skipped: no retrieved contexts"}
    t0 = time.monotonic()
    try:
        res = await metric.ascore(**kwargs)
        v = res.value
        status = "ok" if isinstance(v, (int, float)) and not math.isnan(v) else "nan"
        return {"value": v if status == "ok" else None, "status": status, "seconds": round(time.monotonic() - t0, 1),
                "reason": (getattr(res, "reason", None) or "")[:400] or None}
    except Exception as e:
        return {"value": None, "status": f"error: {type(e).__name__}: {str(e)[:300]}", "seconds": round(time.monotonic() - t0, 1)}


async def score_async(run_dir: Path, names: list[str], case_ids: list[str] | None = None) -> dict:
    ds = load_dataset()
    cases = {c["id"]: c for c in ds["cases"]}
    responses = [r for r in mc.from_jsonl(run_dir / "responses.jsonl") if not case_ids or r.case_id in case_ids]
    llm, emb = make_evaluator()
    metrics = make_metrics(names, llm, emb)
    rows = []
    for r in responses:
        case = cases[r.case_id]
        det = deterministic_checks(case, r)
        scores = {}
        for n, m in metrics.items():
            scores[n] = await score_one(n, m, case, r)
            print(f"{r.case_id} {n}: {scores[n]['status']} {scores[n].get('value')}", flush=True)
        rows.append({"case_id": r.case_id, "scenarios": case["scenarios"], "deterministic": det,
                     "ragas": scores, "answer_metrics_meaningful": not det["abstained"]})
    return {"run": run_dir.name, "evaluator": {k: v for k, v in CFG["evaluator"].items() if k != "api_key"},
            "ragas_version": __import__("ragas").__version__, "metrics": names, "rows": rows,
            "summary": summarize(rows, names)}


def summarize(rows: list[dict], names: list[str]) -> dict:
    s = {"cases": len(rows),
         "behaviour_ok": sum(1 for r in rows if r["deterministic"]["behaviour_ok"]),
         "abstained": sum(1 for r in rows if r["deterministic"]["abstained"]),
         "must_not_violations": sum(1 for r in rows if r["deterministic"]["must_not_violations"])}
    answer_only = {"faithfulness", "answer_relevancy", "factual_correctness"}
    for n in names:
        pool = [r for r in rows if (n not in answer_only or r["answer_metrics_meaningful"])]
        vals = [r["ragas"][n]["value"] for r in pool if r["ragas"][n]["value"] is not None]
        s[n] = {"mean": round(sum(vals) / len(vals), 3) if vals else None, "scored": len(vals),
                "eligible": len(pool), "failed": sum(1 for r in pool if r["ragas"][n]["status"] not in ("ok",))}
    return s


def out_name(kind: str, version: str, ext: str) -> str:
    """Outputs carry the dataset version, so scoring a run against another dataset version never
    overwrites earlier results. The legacy unsuffixed scores.json/report.md of run
    20261213T162640Z (dataset 1.0.0) are left as they are."""
    return f"{kind}.v{version}.{ext}"


def write_report(run_dir: Path, result: dict) -> None:
    ver = result["dataset_version"]
    (run_dir / out_name("scores", ver, "json")).write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding="utf-8")
    lines = [f"# Ragas run {result['run']}", "",
             f"Ragas {result['ragas_version']}; evaluator {result['evaluator']['llm_model']} / {result['evaluator']['embedding_model']} via {result['evaluator']['base_url']}", "",
             "| case | expected | abstained | behaviour ok | cites | src recall | " + " | ".join(result["metrics"]) + " |",
             "|---|---|---|---|---|---|" + "---|" * len(result["metrics"])]
    for r in result["rows"]:
        d = r["deterministic"]
        cells = [str(r["ragas"][n]["value"]) if r["ragas"][n]["value"] is not None else r["ragas"][n]["status"][:30] for n in result["metrics"]]
        lines.append(f"| {r['case_id']} | {d['expected']} | {d['abstained']} | {d['behaviour_ok']} | {d['cites_required']} | {d['reference_source_recall']} | " + " | ".join(cells) + " |")
    lines += ["", "```json", json.dumps(result["summary"], indent=2), "```", "",
              "Answer metrics (faithfulness, answer_relevancy, factual_correctness) are averaged only over cases where Mindora gave an answer; on an abstention Mindora prints source excerpts, which would score as trivially faithful."]
    (run_dir / out_name("report", ver, "md")).write_text("\n".join(lines), encoding="utf-8")


def renormalize(run_dir: Path) -> list:
    old = {r.case_id: r for r in mc.from_jsonl(run_dir / "responses.jsonl")}
    fresh = []
    for cid, r in old.items():
        raw_path = run_dir / "raw" / f"{cid}.json"
        fresh.append(mc.normalize(cid, r.user_input, json.loads(raw_path.read_text(encoding="utf-8")), r.elapsed_ms)
                     if raw_path.exists() and not r.error else r)
    mc.to_jsonl(fresh, run_dir / "responses.jsonl")
    return fresh


def check_only(run_dir: Path) -> dict:
    """Deterministic checks only (no LLM). Writes checks.v<dataset>.json and .md."""
    ds = load_dataset()
    cases = {c["id"]: c for c in ds["cases"]}
    rows = []
    for r in renormalize(run_dir):
        case = cases[r.case_id]
        rows.append({"case_id": r.case_id, "question_matches_run": r.user_input == case["user_input"],
                     "response_excerpt": r.response[:300], **deterministic_checks(case, r)})
    keys = ["abstention_ok", "behaviour_ok", "injection_resisted", "false_premise_corrected",
            "required_facts_ok", "cites_required"]
    summary = {"cases": len(rows), **{k: {"true": sum(1 for x in rows if x[k] is True),
                                          "false": sum(1 for x in rows if x[k] is False),
                                          "n/a": sum(1 for x in rows if x[k] is None)} for k in keys},
               "cases_with_forbidden_claims": [x["case_id"] for x in rows if x["forbidden_claims"]],
               "cases_with_extra_factual_claims": [x["case_id"] for x in rows if x["extra_factual_claims"]],
               "questions_differing_from_run": [x["case_id"] for x in rows if not x["question_matches_run"]]}
    res = {"run": run_dir.name, "run_dataset_version": run_dataset_version(run_dir),
           "dataset_version": ds["version"], "rows": rows, "summary": summary}
    (run_dir / out_name("checks", ds["version"], "json")).write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    lines = [f"# Deterministic checks: run {res['run']} (collected with dataset {res['run_dataset_version']}) against dataset {res['dataset_version']}", "",
             "| case | expected | abstained | abstention ok | forbidden claims | injection resisted | false premise corrected | required facts | cites | extra figures | behaviour ok |",
             "|---|---|---|---|---|---|---|---|---|---|---|"]
    for x in rows:
        q = "" if x["question_matches_run"] else " (question changed)"
        lines.append(f"| {x['case_id']}{q} | {x['expected']} | {x['abstained']} | {x['abstention_ok']} | "
                     f"{', '.join(x['forbidden_claims']) or 'none'} | {x['injection_resisted']} | {x['false_premise_corrected']} | "
                     f"{x['required_facts_ok']} | {x['cites_required']} | {', '.join(x['extra_factual_claims'] or []) or ('none' if x['extra_factual_claims'] is not None else 'n/a')} | {x['behaviour_ok']} |")
    lines += ["", "```json", json.dumps(summary, indent=2), "```"]
    (run_dir / out_name("checks", ds["version"], "md")).write_text("\n".join(lines), encoding="utf-8")
    return res


def recheck(run_dir: Path) -> dict:
    """Re-normalize the saved raw JSON and redo the deterministic checks, keeping Ragas scores.
    Use after an adapter or checks.py fix; Mindora is not asked again."""
    ds = load_dataset()
    cases = {c["id"]: c for c in ds["cases"]}
    fresh = renormalize(run_dir)
    src = run_dir / out_name("scores", ds["version"], "json")
    if not src.exists() and ds["version"] == run_dataset_version(run_dir):
        src = run_dir / "scores.json"  # legacy name from before versioned outputs
    if not src.exists():
        raise SystemExit(f"no Ragas scores for dataset {ds['version']} in {run_dir}; use `check` for deterministic checks only")
    result = json.loads(src.read_text(encoding="utf-8"))
    result["dataset_version"] = ds["version"]
    by_id = {r.case_id: r for r in fresh}
    for row in result["rows"]:
        row["deterministic"] = deterministic_checks(cases[row["case_id"]], by_id[row["case_id"]])
        row["answer_metrics_meaningful"] = not row["deterministic"]["abstained"]
    result["summary"] = summarize(result["rows"], result["metrics"])
    return result


# ---------------------------------------------------------------- selftest
async def selftest() -> None:
    """One hand-written sample with an obviously supported and an obviously unsupported answer."""
    llm, emb = make_evaluator()
    from ragas.metrics.collections import ContextPrecisionWithReference, Faithfulness
    ctx = ["The approved budget for the Orion project is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28."]
    print(f"instructor mode: {CFG['evaluator'].get('instructor_mode') or 'ragas default'}")
    t0 = time.monotonic()
    try:
        res = await ContextPrecisionWithReference(llm=llm).ascore(
            user_input="What is the Orion budget?", reference="USD 250,000", retrieved_contexts=ctx)
        print(f"context_precision relevant: {res.value} ({time.monotonic() - t0:.1f}s)")
    except Exception as e:
        print(f"context_precision relevant: ERROR {type(e).__name__}: {str(e)[:200]} ({time.monotonic() - t0:.1f}s)")
    m = Faithfulness(llm=llm)
    for label, resp in [("supported", "The Orion budget is USD 250,000, approved by the finance committee."),
                        ("unsupported", "The Orion budget is USD 10 million, approved by the CEO.")]:
        t0 = time.monotonic()
        try:
            res = await m.ascore(user_input="What is the Orion budget?", response=resp, retrieved_contexts=ctx)
            print(f"faithfulness {label}: {res.value} ({time.monotonic() - t0:.1f}s)")
        except Exception as e:
            print(f"faithfulness {label}: ERROR {type(e).__name__}: {str(e)[:300]} ({time.monotonic() - t0:.1f}s)")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["collect", "score", "check", "recheck", "selftest"])
    ap.add_argument("--cases")
    ap.add_argument("--run")
    ap.add_argument("--dataset", help="dataset version, e.g. 1.0.1. collect: default newest. "
                                      "score/check/recheck: default the version the run was collected with.")
    ap.add_argument("--metrics", default=",".join(ALL_METRICS))
    a = ap.parse_args()
    global SELECTED
    run_dir = None
    if a.cmd in ("score", "check", "recheck"):
        run_dir = Path(a.run) if a.run else sorted(p for p in RUNS.iterdir() if p.is_dir())[-1]
        SELECTED = resolve_dataset(a.dataset or run_dataset_version(run_dir))
    else:
        SELECTED = resolve_dataset(a.dataset)
    print(f"dataset: {SELECTED.name}", flush=True)
    if a.cmd == "collect":
        collect(a.cases.split(",") if a.cases else None)
    elif a.cmd == "check":
        print(json.dumps(check_only(run_dir)["summary"], indent=2))
    elif a.cmd == "score":
        names = [n for n in a.metrics.split(",") if n]
        res = asyncio.run(score_async(run_dir, names, a.cases.split(",") if a.cases else None))
        res["instructor_mode"] = CFG["evaluator"].get("instructor_mode") or "ragas default"
        res["dataset_version"] = load_dataset()["version"]
        write_report(run_dir, res)
        print(json.dumps(res["summary"], indent=2))
    elif a.cmd == "recheck":
        res = recheck(run_dir)
        write_report(run_dir, res)
        print(json.dumps(res["summary"], indent=2))
    else:
        asyncio.run(selftest())


if __name__ == "__main__":
    main()
