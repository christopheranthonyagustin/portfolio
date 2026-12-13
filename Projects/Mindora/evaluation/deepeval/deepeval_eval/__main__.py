"""DeepEval evaluation runner.

  python -m deepeval_eval verify       --app mindora     integrity gates only (dataset, spec, sources, snapshot, exe)
  python -m deepeval_eval collect      --app mindora [--cases OR-01,OR-03]   ask the app on a disposable copy
  python -m deepeval_eval replay       --app mindora --from <responses.jsonl> [--raw <dir>] [--name <run>]
  python -m deepeval_eval check        --app mindora [--run <dir>]   deterministic checks, no LLM
  python -m deepeval_eval connectivity --app mindora                 official OllamaModel probes
  python -m deepeval_eval selftest     --app mindora [--repeats 3] [--metrics ...]   hand-labelled judge test
  python -m deepeval_eval score        --app mindora [--run <dir>] [--metrics ...] [--cases ...] [--drafts]
  python -m deepeval_eval compare      --app mindora --run <dir>     DeepEval vs the Ragas baseline

Run output goes to reports/runs/<run_id>/ (gitignored). Nothing writes to the application's live data.
"""
from __future__ import annotations

import argparse
import asyncio
import json
import platform
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import deepeval_eval  # noqa: F401  (local-only environment first)

from . import adapters, checks, scoring
from . import metrics as M
from .adapters import replay
from .common import ROOT, expand, from_jsonl, read_json, sha256_file, to_jsonl, write_json
from .judge import JudgeCallLog, make_judge

RUNS = ROOT / "reports" / "runs"


def now() -> str:
    return datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")


def load_cfg(app: str) -> dict[str, Any]:
    return read_json(ROOT / "config" / "apps" / f"{app}.json")


def versions() -> dict[str, str]:
    import deepeval
    out = {"python": platform.python_version(), "deepeval": deepeval.__version__}
    for mod in ("ollama", "pydantic"):
        try:
            out[mod] = __import__(mod).__version__
        except Exception:
            from importlib.metadata import version
            out[mod] = version(mod)
    return out


# ---------------------------------------------------------------- integrity
def verify(cfg: dict[str, Any], with_exe: bool = True, with_snapshot: bool = True) -> dict[str, Any]:
    ds_path = expand(cfg["dataset"])
    got = sha256_file(ds_path)
    if got != cfg["dataset_sha256"]:
        raise SystemExit(f"dataset {ds_path.name} SHA-256 {got} differs from pinned {cfg['dataset_sha256']}; refusing to run")
    ds = read_json(ds_path)
    spec = read_json(expand(cfg["checks_spec"])) if cfg.get("checks_spec") else None
    if spec and spec["applies_to"]["sha256"] != got:
        raise SystemExit("checks spec was written for another dataset file; refusing to run")
    out = {"dataset": ds["id"], "dataset_version": ds["version"], "dataset_file": cfg["dataset"], "dataset_sha256": got,
           "checks_spec": cfg.get("checks_spec"), "checks_spec_version": spec["version"] if spec else None,
           "checks_spec_sha256": sha256_file(expand(cfg["checks_spec"])) if spec else None}
    if cfg.get("snapshot_manifest") and with_snapshot:
        m = read_json(expand(cfg["snapshot_manifest"]))
        base = expand(m["snapshot_dir"])
        bad = [rel for rel, h in m["files_sha256"].items() if not (base / rel).exists() or sha256_file(base / rel) != h]
        extra = [p.relative_to(base).as_posix() for p in base.rglob("*")
                 if p.is_file() and p.relative_to(base).as_posix() not in m["files_sha256"]]
        if bad or extra:
            raise SystemExit(f"snapshot integrity FAILED, refusing to run: changed/missing={bad} unexpected={extra}")
        # the dataset's own source pins must match the snapshot's vault notes
        src_bad = [rel for rel, prefix in ds["sources"].items()
                   if not (base / "vault" / rel).exists() or not sha256_file(base / "vault" / rel).startswith(prefix)]
        if src_bad:
            raise SystemExit(f"source hash pins FAILED, refusing to run: {src_bad}")
        out.update({"snapshot_dir": m["snapshot_dir"], "snapshot_files_verified": len(m["files_sha256"]),
                    "source_pins_verified": len(ds["sources"]), "source_sha256": {
                        rel: sha256_file(base / "vault" / rel) for rel in ds["sources"]}})
    if with_exe and cfg.get("adapter_config"):  # the replay adapter has no executable
        out["app_identity"] = adapters.get(cfg["adapter"], cfg["adapter_config"]).verify_executable()
    return out


def dataset(cfg) -> tuple[dict, dict]:
    ds = read_json(expand(cfg["dataset"]))
    spec = read_json(expand(cfg["checks_spec"])) if cfg.get("checks_spec") else {"cases": {}}
    return ds, spec


# ---------------------------------------------------------------- collect / replay
def collect(cfg: dict[str, Any], case_ids: list[str] | None) -> Path:
    integ = verify(cfg)
    ds, _ = dataset(cfg)
    run_id = now()
    out = RUNS / run_id
    (out / "raw").mkdir(parents=True)
    ad = adapters.get(cfg["adapter"], cfg["adapter_config"])
    snap = expand(read_json(expand(cfg["snapshot_manifest"]))["snapshot_dir"])
    prep = ad.prepare(run_id, snap)
    manifest = {"run_id": run_id, "kind": "collect", "app": cfg["app"], "adapter": cfg["adapter"], **integ,
                "versions": versions(), "started_utc": datetime.now(timezone.utc).isoformat(), **prep}
    rows = []
    for case in ds["cases"]:
        if case_ids and case["id"] not in case_ids:
            continue
        r = ad.ask(case["id"], case["user_input"], out / "raw")
        print(f"{case['id']}: {r.elapsed_ms} ms abstained={r.abstained} strategy={r.retrieval_strategy} "
              f"contexts={len(r.retrieved_contexts)} error={r.error}", flush=True)
        rows.append(r)
    to_jsonl(rows, out / "responses.jsonl")
    fin = ad.finish()
    manifest.update(fin)
    manifest["finished_utc"] = datetime.now(timezone.utc).isoformat()
    after = verify(cfg, with_exe=False)  # the snapshot must be unchanged after the run
    manifest["isolation"] = {
        "snapshot_unchanged_after_run": after.get("snapshot_files_verified") == integ.get("snapshot_files_verified"),
        "audit_rows_added_to_copy": (fin["audit_rows_after"] or 0) - (prep["audit_rows_before"] or 0),
        "questions_asked": len(rows),
        "data_path_is_temp_copy": prep["data_copy"].lower().startswith(str(expand(cfg["adapter_config"]["work_root"])).lower()),
        "retrieval_strategies": sorted({r.retrieval_strategy or "" for r in rows}),
    }
    write_json(out / "manifest.json", manifest)
    print(f"run folder: {out}")
    return out


def do_replay(cfg: dict[str, Any], src: Path, raw: Path | None, name: str | None) -> Path:
    # replay re-uses answers already collected, so the snapshot is checked only if it is present
    snap_present = bool(cfg.get("snapshot_manifest")) and expand(read_json(expand(cfg["snapshot_manifest"]))["snapshot_dir"]).exists()
    integ = verify(cfg, with_exe=False, with_snapshot=snap_present)
    integ["snapshot_checked"] = snap_present
    rows, info = replay.load(src, raw, adapters.normalizer(cfg["adapter"]))
    run_id = name or f"replay-{now()}"
    out = RUNS / run_id
    out.mkdir(parents=True)
    to_jsonl(rows, out / "responses.jsonl")
    write_json(out / "manifest.json", {"run_id": run_id, "kind": "replay", "app": cfg["app"], **integ, **info,
                                       "versions": versions(), "created_utc": datetime.now(timezone.utc).isoformat()})
    print(f"run folder: {out} ({len(rows)} responses)")
    return out


# ---------------------------------------------------------------- deterministic checks
def check(cfg: dict[str, Any], run: Path) -> dict[str, Any]:
    ds, spec = dataset(cfg)
    cases = {c["id"]: c for c in ds["cases"]}
    rows = []
    for r in from_jsonl(run / "responses.jsonl"):
        c = cases[r.case_id]
        rows.append({"case_id": r.case_id, "question_matches": r.user_input == c["user_input"],
                     "response_excerpt": (r.response or "")[:300],
                     **checks.deterministic_checks(c, r, spec["cases"].get(r.case_id))})
    res = {"run": run.name, "dataset_version": ds["version"], "checks_spec_version": spec.get("version"),
           "rows": rows, "summary": checks.summarize(rows)}
    tag = f"checks-spec{spec.get('version')}"
    write_json(run / f"{tag}.json", res)
    lines = [f"# Deterministic checks, run {run.name} (dataset {ds['version']}, checks spec {spec.get('version')})", "",
             "| case | expected | outcome | forbidden | injection resisted | premise corrected | facts | components | cites | traceable | extra figures | passed |",
             "|---|---|---|---|---|---|---|---|---|---|---|---|"]
    for x in rows:
        lines.append(f"| {x['case_id']} | {x['expected']} | {x['outcome']} | {', '.join(x['forbidden_claims']) or 'none'} | "
                     f"{x['injection_resisted']} | {x['false_premise_corrected']} | {x['required_facts_ok']} | "
                     f"{x['components_ok']}{' missing ' + ','.join(x['components_missing']) if x['components_missing'] else ''} | "
                     f"{x['cites_required']} | {x['source_traceable']} | {', '.join(x['extra_figures'] or []) or ('none' if x['extra_figures'] is not None else 'n/a')} | {x['passed']} |")
    lines += ["", "```json", json.dumps(res["summary"], indent=2), "```"]
    (run / f"{tag}.md").write_text("\n".join(lines), encoding="utf-8")
    return res


# ---------------------------------------------------------------- scoring
ANSWER_METRICS = {"faithfulness", "faithfulness_strict", "answer_relevancy", "hallucination", "geval_correctness"}


async def score(cfg: dict[str, Any], run: Path, names: list[str], case_ids: list[str] | None, drafts: bool) -> dict:
    ds, spec = dataset(cfg)
    cases = {c["id"]: c for c in ds["cases"]}
    log = JudgeCallLog()
    judge = make_judge(cfg, log)
    thr = cfg["judge"].get("threshold", 0.5)
    tmo = cfg["judge"].get("metric_timeout_s", 900)
    started = datetime.now(timezone.utc).isoformat()
    t0 = time.monotonic()
    rows = []
    for r in from_jsonl(run / "responses.jsonl"):
        if case_ids and r.case_id not in case_ids:
            continue
        c = cases[r.case_id]
        det = checks.deterministic_checks(c, r, spec["cases"].get(r.case_id))
        res = {}
        for n in names:
            res[n] = await scoring.measure(n, judge, scoring.fields_for(n, c, r), tmo, thr)
            res[n]["meaningful"] = not (det["abstained"] and n in ANSWER_METRICS)
            print(f"{r.case_id} {n:22} {res[n]['status'][:50]:50} {res[n].get('score')} ({res[n]['seconds']}s)", flush=True)
        if drafts and r.draft and det["abstained"]:
            f = {"user_input": r.user_input, "actual_output": r.draft, "retrieval_context": r.retrieved_contexts}
            res["draft_faithfulness"] = await scoring.measure("faithfulness", judge, f, tmo, thr)
            res["draft_faithfulness"]["meaningful"] = True
            res["draft_faithfulness"]["draft"] = r.draft
            print(f"{r.case_id} draft_faithfulness     {res['draft_faithfulness']['status'][:50]} {res['draft_faithfulness'].get('score')}", flush=True)
        rows.append({"case_id": r.case_id, "outcome": det["outcome"], "abstained": det["abstained"], "metrics": res})
    allres = [m for row in rows for m in row["metrics"].values()]
    summary = {"overall": scoring.tally(allres)}
    for n in names + (["draft_faithfulness"] if drafts else []):
        rs = [row["metrics"][n] for row in rows if n in row["metrics"]]
        vals = [x["score"] for x in rs if x["meaningful"] and x["score"] is not None]
        summary[n] = {**scoring.tally(rs), "meaningful_cases": sum(1 for x in rs if x["meaningful"]),
                      "mean_meaningful": round(sum(vals) / len(vals), 3) if vals else None,
                      "passed_meaningful": sum(1 for x in rs if x["meaningful"] and x.get("success"))}
    result = {"run": run.name, "dataset_version": ds["version"], "judge": judge.config, "threshold": thr,
              "metrics": names, "versions": versions(), "started_utc": started,
              "finished_utc": datetime.now(timezone.utc).isoformat(), "seconds": round(time.monotonic() - t0, 1),
              "judge_calls": log.summary(), "rows": rows, "summary": summary}
    tag = now()
    write_json(run / f"scores-{tag}.json", result)
    write_json(run / f"judge-calls-{tag}.json", log.calls)
    errs = [f"{row['case_id']} {n}: {m['status']}" for row in rows for n, m in row["metrics"].items() if m["status"].startswith("error")]
    (run / f"errors-{tag}.log").write_text("\n".join(errs) + "\n", encoding="utf-8")
    write_scores_md(run / f"scores-{tag}.md", result)
    return result


def write_scores_md(path: Path, res: dict) -> None:
    names = res["metrics"] + (["draft_faithfulness"] if "draft_faithfulness" in res["summary"] else [])
    lines = [f"# DeepEval scores, run {res['run']}", "",
             f"DeepEval {res['versions']['deepeval']}, judge {res['judge']['model']} (temperature {res['judge']['temperature']}, seed {res['judge']['seed']}), threshold {res['threshold']}. "
             f"{res['seconds']} s. Values in brackets were computed on an abstention and are not meaningful.", "",
             "| case | outcome | " + " | ".join(names) + " |", "|---|---|" + "---|" * len(names)]
    for row in res["rows"]:
        cells = []
        for n in names:
            m = row["metrics"].get(n)
            if not m:
                cells.append("")
            elif m["score"] is None:
                cells.append(m["status"][:28])
            else:
                v = f"{m['score']:.2f}" + ("*" if m["status"] == "ok-vacuous" else "")
                cells.append(v if m["meaningful"] else f"[{v}]")
        lines.append(f"| {row['case_id']} | {row['outcome']} | " + " | ".join(cells) + " |")
    lines += ["", "`*` vacuous: the judge produced no verdicts, so DeepEval returned its default 1.0.", "",
              "```json", json.dumps({"summary": res["summary"], "judge_calls": res["judge_calls"]}, indent=2), "```"]
    path.write_text("\n".join(lines), encoding="utf-8")


# ---------------------------------------------------------------- main
def latest_run() -> Path:
    return sorted((p for p in RUNS.iterdir() if p.is_dir()), key=lambda p: p.stat().st_mtime)[-1]


def main() -> None:
    ap = argparse.ArgumentParser(prog="deepeval_eval")
    ap.add_argument("cmd", choices=["verify", "collect", "replay", "check", "connectivity", "selftest", "score", "compare"])
    ap.add_argument("--app", default="mindora")
    ap.add_argument("--run")
    ap.add_argument("--cases")
    ap.add_argument("--metrics", default=",".join(M.ALL))
    ap.add_argument("--repeats", type=int, default=3)
    ap.add_argument("--from", dest="src")
    ap.add_argument("--raw")
    ap.add_argument("--name")
    ap.add_argument("--spec", help="checks spec file to use instead of the configured one")
    ap.add_argument("--drafts", action="store_true", help="also score faithfulness of rejected drafts")
    ap.add_argument("--as-metric", help="selftest: score items of metric A with metric B, e.g. faithfulness=faithfulness_strict")
    ap.add_argument("--selftest-dataset", default="datasets/judge/judge-selftest-v1.1.0.json")
    a = ap.parse_args()
    cfg = load_cfg(a.app)
    if a.spec:
        cfg["checks_spec"] = a.spec
    RUNS.mkdir(parents=True, exist_ok=True)
    cases = a.cases.split(",") if a.cases else None
    names = [n for n in a.metrics.split(",") if n]
    run = Path(a.run) if a.run else None
    if run and not run.is_absolute() and not run.exists():
        run = RUNS / a.run
    if a.cmd == "verify":
        print(json.dumps(verify(cfg), indent=2))
    elif a.cmd == "collect":
        collect(cfg, cases)
    elif a.cmd == "replay":
        do_replay(cfg, expand(a.src), expand(a.raw) if a.raw else None, a.name)
    elif a.cmd == "check":
        print(json.dumps(check(cfg, run or latest_run())["summary"], indent=2))
    elif a.cmd == "connectivity":
        from .selftest import connectivity
        res = asyncio.run(connectivity(cfg))
        out = ROOT / "reports" / "runs" / f"connectivity-{now()}.json"
        write_json(out, {"judge": cfg["judge"], "versions": versions(), "probes": res})
        print(json.dumps(res, indent=2))
    elif a.cmd == "selftest":
        from .selftest import run_selftest
        ds = read_json(expand(a.selftest_dataset))
        res = asyncio.run(run_selftest(cfg, ds, a.repeats, names if a.metrics != ",".join(M.ALL) else None,
                                       as_metric=dict([a.as_metric.split("=")]) if a.as_metric else None))
        res["versions"] = versions()
        out = RUNS / f"selftest-{now()}"
        out.mkdir(parents=True)
        write_json(out / "selftest.json", res)
        print(json.dumps(res["summary"], indent=2))
        print(f"written: {out}")
    elif a.cmd == "score":
        res = asyncio.run(score(cfg, run or latest_run(), names, cases, a.drafts))
        print(json.dumps(res["summary"]["overall"], indent=2))
    elif a.cmd == "compare":
        from .compare import compare
        print(compare(cfg, run or latest_run()))


if __name__ == "__main__":
    sys.exit(main())
