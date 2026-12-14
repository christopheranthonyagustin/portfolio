"""Analyse a traced Orion run in the local Phoenix (2026-12-14).

    .venv\\Scripts\\python.exe -I scripts\\analyze.py <run-folder> [project]

Reads spans through phoenix-client 5.0.0, rebuilds each query's stage timings, ClaimGate decisions and conflicts,
applies the dataset's own deterministic required_facts check (no LLM judge), annotates the root and ClaimGate spans,
uploads the dataset and records a replay experiment. Writes analysis.json and analysis.md into the run folder.
Ground truth is only read. Talks only to http://127.0.0.1:6006.
"""
from __future__ import annotations

import json
import re
import statistics
import sys
from collections import defaultdict
from pathlib import Path

import pandas as pd
from datetime import datetime

from phoenix.client import Client

BASE_URL = "http://127.0.0.1:6006"
HERE = Path(__file__).resolve().parent
MINDORA = HERE.parents[2]
DATASET = MINDORA / "evaluation" / "ragas" / "datasets" / "orion-synthetic-v1.0.1.json"
STAGES = ["mindora.route", "mindora.retrieve", "mindora.retrieve.lexical", "mindora.retrieve.embed_query", "mindora.retrieve.dense",
          "mindora.retrieve.fusion", "mindora.retrieve.rerank", "mindora.context", "mindora.answer", "mindora.llm.generate",
          "mindora.llm.regenerate", "mindora.claim_gate", "mindora.response"]


def nested(attrs, *path, default=None):
    cur = attrs
    for p in path:
        if not isinstance(cur, dict) or p not in cur:
            return default
        cur = cur[p]
    return cur


def facts_ok(case: dict, text: str) -> tuple[bool, list[str]]:
    missing = [rx for rx in case.get("required_facts", []) if not re.search(rx, text or "")]
    return not missing, missing


def main() -> int:
    run = Path(sys.argv[1]).resolve()
    project = sys.argv[2] if len(sys.argv) > 2 else json.loads((run / "run.json").read_text())["project"]
    cases = {c["user_input"]: c for c in json.loads(DATASET.read_text(encoding="utf-8"))["cases"]}
    client = Client(base_url=BASE_URL)
    df = client.spans.get_spans_dataframe(project_identifier=project, limit=20000)
    # Only this run: spans that started after the run folder's UTC stamp (earlier runs share the project).
    started = pd.Timestamp(datetime.strptime(run.name, "%Y%m%dT%H%M%SZ"), tz="UTC")
    df = df[df["start_time"] >= started]
    df["ms"] = (df["end_time"] - df["start_time"]).dt.total_seconds() * 1000

    traces = []
    for trace_id, spans in df.groupby("context.trace_id"):
        root = spans[spans["name"] == "mindora.query"]
        if root.empty:
            continue
        r = root.iloc[0]
        question = r.get("attributes.input.value")
        case = cases.get(question)
        if case is None:
            continue
        m = r["attributes.mindora"] or {}
        gates = spans[spans["name"] == "mindora.claim_gate"].sort_values("start_time")
        gate_rows = []
        for _, g in gates.iterrows():
            ga = nested(g["attributes.mindora"], "gate") or {}
            gate_rows.append({"span_id": g["context.span_id"], "draft": ga.get("draft"), "accepted": ga.get("accepted"),
                              "stage": ga.get("stage"), "claims": ga.get("claims"), "kept": ga.get("kept"),
                              "contradicted": ga.get("claims.contradicted"), "unsupported": ga.get("claims.unsupported"),
                              "disclose_issues": sum(1 for c in (ga.get("claim") or []) if "states otherwise" in (c.get("issues") or ""))})
        llm = spans[spans["span_kind"] == "LLM"]
        resp = spans[spans["name"] == "mindora.response"]
        ra = nested(resp.iloc[0]["attributes.mindora"], "response") if not resp.empty else {}
        retr = spans[spans["name"] == "mindora.retrieve"]
        rta = nested(retr.iloc[0]["attributes.mindora"], "retrieval") if not retr.empty else {}
        text = r.get("attributes.output.value") or ""
        ok, missing = facts_ok(case, text)
        answered = bool(nested(m, "answer", "grounding_validated"))
        traces.append({
            "trace_id": trace_id, "root_span_id": r["context.span_id"], "case": case["id"], "start": str(r["start_time"]),
            "status": r["status_code"], "total_ms": round(r["ms"], 1),
            "stage_ms": {s: round(float(spans[spans["name"] == s]["ms"].sum()), 1) for s in STAGES if (spans["name"] == s).any()},
            "generator": nested(m, "answer", "generator"), "stage": nested(m, "answer", "stage"),
            "overridden_stage": nested(m, "answer", "overridden_stage"), "grounded": answered,
            "conflicts": nested(m, "answer", "conflicts"), "rejections": nested(m, "answer", "rejections"),
            "llm_calls": int(len(llm)), "prompt_tokens": int(llm["attributes.llm.token_count.prompt"].fillna(0).sum()),
            "completion_tokens": int(llm["attributes.llm.token_count.completion"].fillna(0).sum()),
            "retrieval_strategy": (rta or {}).get("strategy"), "retrieval_fallback": (rta or {}).get("fallback"),
            "citations": (ra or {}).get("citations"), "conflict_override": (ra or {}).get("conflict_override"),
            "gates": gate_rows, "required_facts_ok": ok and (answered or case["expect"] != "answer"), "missing_facts": missing,
            "answer": text[:600],
        })
    traces.sort(key=lambda t: (t["case"], t["start"]))
    by_case = defaultdict(list)
    for t in traces:
        by_case[t["case"]].append(t)

    # Annotations: deterministic (CODE) labels on the root span and on every ClaimGate span.
    for t in traces:
        client.spans.add_span_annotation(span_id=t["root_span_id"], annotation_name="orion_required_facts", annotator_kind="CODE",
                                         label="pass" if t["required_facts_ok"] else "fail", score=1.0 if t["required_facts_ok"] else 0.0,
                                         explanation="dataset required_facts regexes and expect=answer" + (f"; missing {t['missing_facts']}" if t["missing_facts"] else ""),
                                         sync=True)
        for g in t["gates"]:
            client.spans.add_span_annotation(span_id=g["span_id"], annotation_name="claim_gate_decision", annotator_kind="CODE",
                                             label="accepted" if g["accepted"] else "rejected", score=1.0 if g["accepted"] else 0.0,
                                             explanation=f"{g['draft']}: {g['stage']}", sync=True)

    # Dataset (new name, never replaces another) and a replay experiment of the first repeat with the same deterministic check.
    ds_name = f"orion-synthetic-v1.0.1-{run.name}"
    ordered = [c for c in json.loads(DATASET.read_text(encoding="utf-8"))["cases"]]
    dataset = client.datasets.create_dataset(
        name=ds_name, dataset_description="Orion synthetic v1.0.1 (read-only copy of the owner-approved dataset)",
        inputs=[{"question": c["user_input"]} for c in ordered],
        outputs=[{"reference": c.get("reference", ""), "required_facts": c.get("required_facts", []), "expect": c["expect"]} for c in ordered],
        metadata=[{"id": c["id"], "scenarios": c["scenarios"]} for c in ordered])
    first = {t["case"]: t for t in reversed(traces)}  # earliest repeat wins
    by_question = {c["user_input"]: first.get(c["id"]) for c in ordered}

    def replay(input):  # the recorded answer of repeat 1: no model call happens in the experiment
        t = by_question.get(input["question"])
        return {"answer": t["answer"] if t else "", "grounded": bool(t and t["grounded"])}

    def required_facts(output, expected):
        missing = [rx for rx in expected["required_facts"] if not re.search(rx, output["answer"])]
        ok = not missing and (output["grounded"] or expected["expect"] != "answer")
        return {"score": 1.0 if ok else 0.0, "label": "pass" if ok else "fail", "explanation": f"missing {missing}" if missing else "all facts present"}

    experiment = client.experiments.run_experiment(dataset=dataset, task=replay, evaluators=[required_facts],
                                                   experiment_name=f"mindora-cf6d44b0-replay-{run.name}",
                                                   experiment_metadata={"build": "cf6d44b0 + instrumentation", "run": run.name},
                                                   print_summary=False)

    summary = {}
    for cid, ts in sorted(by_case.items()):
        totals = [t["total_ms"] for t in ts]
        summary[cid] = {
            "runs": len(ts), "required_facts_pass": sum(t["required_facts_ok"] for t in ts), "grounded": sum(t["grounded"] for t in ts),
            "generators": sorted({t["generator"] for t in ts}), "gate_rejections": sum(sum(1 for g in t["gates"] if not g["accepted"]) for t in ts),
            "conflicts": sorted({t["conflicts"] for t in ts}), "median_ms": round(statistics.median(totals), 1),
            "median_llm_ms": round(statistics.median([t["stage_ms"].get("mindora.llm.generate", 0) + t["stage_ms"].get("mindora.llm.regenerate", 0) for t in ts]), 1),
            "median_retrieve_ms": round(statistics.median([t["stage_ms"].get("mindora.retrieve", 0) for t in ts]), 1),
            "prompt_tokens_median": statistics.median([t["prompt_tokens"] for t in ts]),
            "identical_answers": len({t["answer"] for t in ts}) == 1,
        }
    exp_id = getattr(experiment, "id", None) or (experiment.get("experiment_id") if isinstance(experiment, dict) else None)
    out = {"project": project, "spans": int(len(df)), "traces": len(traces), "dataset": ds_name, "experiment": str(exp_id),
           "summary": summary, "traces_detail": traces}
    (run / "analysis.json").write_text(json.dumps(out, indent=2, default=str), encoding="utf-8")

    lines = [f"# Phoenix analysis of run {run.name}", "", f"Project `{project}`: {len(df)} spans, {len(traces)} traces. Dataset `{ds_name}`; experiment `{exp_id}`.", "",
             "| Case | Runs | Facts pass | Grounded | Generator | Gate rejections | Conflicts | Same answer | Median total ms | Median LLM ms | Median retrieve ms | Prompt tokens |",
             "|---|---|---|---|---|---|---|---|---|---|---|---|"]
    for cid, s in summary.items():
        lines.append(f"| {cid} | {s['runs']} | {s['required_facts_pass']} | {s['grounded']} | {', '.join(map(str, s['generators']))} | {s['gate_rejections']} | "
                     f"{', '.join(map(str, s['conflicts']))} | {s['identical_answers']} | {s['median_ms']} | {s['median_llm_ms']} | {s['median_retrieve_ms']} | {s['prompt_tokens_median']} |")
    (run / "analysis.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
