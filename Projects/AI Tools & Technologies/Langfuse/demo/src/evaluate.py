"""Experiment: run the synthetic dataset through two pipeline variants and compare them in Langfuse.

    python evaluate.py [--out experiment.json]
1. Seeds the managed prompt 'orion-answer' from examples/prompts (only if Langfuse has none yet).
2. Upserts dataset 'orion-demo-v1' from examples/evaluation/orion-demo-dataset.json.
3. Runs every item through the 'extractive' and the 'wrong-figures' variant. Each item execution is its own trace,
   marked as a Langfuse v4 experiment item with OTel attributes (tracing.ExperimentItem): Langfuse v4 builds
   experiment runs from these, not from the deprecated POST /api/public/dataset-run-items.
4. Posts deterministic scores on each item's root observation (required_facts, claim_gate_accepted, behaviour)
   and a categorical annotation, then reads experiments, items and scores back. No LLM judge, no external API.
"""
from __future__ import annotations

import argparse
import json
import os
import time
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path

from opentelemetry import trace

from run_demo import wrong_figures
from traced_rag import prompts, tracing
from traced_rag.evaluation import answers_question, load_dataset
from traced_rag.langfuse_api import LangfuseClient, LangfuseError
from traced_rag.pipeline import Pipeline, Settings

ROOT = Path(__file__).resolve().parents[2]


def seed_prompt(client: LangfuseClient) -> dict:
    try:
        return client.get_prompt(prompts.PROMPT_NAME, label="production")
    except LangfuseError as e:
        if e.status != 404:
            raise
    spec = json.loads((ROOT / "examples" / "prompts" / "orion-answer.json").read_text(encoding="utf-8"))
    return client.create_prompt(spec["name"], spec["prompt"], spec["labels"], spec.get("config"), spec.get("commitMessage"))


def wait_for(fetch, ready, timeout_s: float = 90.0):
    deadline, last = time.time() + timeout_s, None
    while time.time() < deadline:
        last = fetch()
        if ready(last):
            return last
        time.sleep(2.0)
    return last


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default=os.environ.get("LANGFUSE_HOST", tracing.DEFAULT_HOST))
    ap.add_argument("--out", default="")
    args = ap.parse_args()
    pk, sk = os.environ["LANGFUSE_PUBLIC_KEY"], os.environ["LANGFUSE_SECRET_KEY"]
    client = LangfuseClient(args.host, pk, sk)
    seed_prompt(client)
    prompt = prompts.load(client)
    ds = load_dataset()
    try:
        client.create_dataset(ds["name"], ds["description"], {"synthetic": True})
    except LangfuseError as e:
        if e.status != 409:
            raise
    for item in ds["items"]:
        client.create_dataset_item(ds["name"], item["id"], item["input"], item["expected_output"], item["metadata"])
    dataset_id = client.get_dataset(ds["name"])["id"]

    started = (datetime.now(timezone.utc) - timedelta(minutes=1)).strftime("%Y-%m-%dT%H:%M:%SZ")
    provider = tracing.start(True, args.host, pk, sk)
    trace.set_tracer_provider(provider)
    stamp = time.strftime("%Y%m%dT%H%M%S")
    results = {}
    try:
        for variant, gen in {"extractive": None, "wrong-figures": wrong_figures}.items():
            pipeline = Pipeline(Settings(capture_content=True), generator=gen, prompt=prompt)
            exp_id, exp_name = uuid.uuid4().hex, f"{variant}-{stamp}"
            rows = []
            for item in ds["items"]:
                q = item["input"]["question"]
                with tracing.TraceAttributes(session_id=f"experiment-{stamp}", user_id="evaluator",
                                             tags=["experiment", variant], release=variant), \
                        tracing.ExperimentItem(exp_id, exp_name, dataset_id, item["id"], item["expected_output"],
                                               f"variant {variant}, prompt {prompt.name} v{prompt.version}"):
                    a = pipeline.ask(q)
                facts = answers_question(q, a.text, ds)
                behaviour_ok = (item["expected_output"]["behaviour"] == "abstain") == (not a.grounded)
                root = a.root_span_id
                client.score(a.trace_id, "required_facts", facts["value"], "NUMERIC", facts["comment"], root)
                client.score(a.trace_id, "claim_gate_accepted", 1 if a.grounded else 0, "BOOLEAN", a.gate_stage, root)
                client.score(a.trace_id, "behaviour", 1 if behaviour_ok else 0, "BOOLEAN",
                             f"expected {item['expected_output']['behaviour']}", root)
                client.score(a.trace_id, "review", "grounded" if a.grounded else "rejected", "CATEGORICAL",
                             "automated annotation (a reviewer can add or override scores in the UI)", root)
                rows.append({"item": item["id"], "trace_id": a.trace_id, "required_facts": facts["value"],
                             "grounded": a.grounded, "behaviour_ok": behaviour_ok, "answer": a.text})
            results[variant] = {"experiment_id": exp_id, "experiment_name": exp_name, "rows": rows}
    finally:
        tracing.stop(provider)

    # Read back what Langfuse built (ingestion is asynchronous).
    names = {r["experiment_name"] for r in results.values()}
    exps = wait_for(lambda: client.experiments(started), lambda xs: names <= {x.get("name") for x in xs})
    n_items = sum(len(r["rows"]) for r in results.values())
    exp_ids = {r["experiment_id"] for r in results.values()}
    items = wait_for(lambda: [i for i in client.experiment_items(started) if i.get("experimentId") in exp_ids],
                     lambda xs: len(xs) >= n_items)
    trace_ids = [row["trace_id"] for r in results.values() for row in r["rows"]]
    scores = wait_for(lambda: client.scores(trace_ids), lambda xs: len(xs) >= 4 * len(trace_ids), 60)

    summary = {"dataset": ds["name"], "dataset_id": dataset_id, "prompt": [prompt.name, prompt.version, prompt.source],
               "experiments_read_back": sorted(x.get("name") for x in exps if x.get("name") in names),
               "experiment_items_read_back": len(items), "scores_read_back": len(scores), "runs": {}}
    for variant, r in results.items():
        rows = r["rows"]
        summary["runs"][variant] = {
            "experiment_name": r["experiment_name"], "items": len(rows),
            "required_facts_mean": round(sum(x["required_facts"] for x in rows) / len(rows), 3),
            "behaviour_pass": sum(x["behaviour_ok"] for x in rows), "rows": rows}
        print(f"{variant:14s} facts={summary['runs'][variant]['required_facts_mean']:.2f} "
              f"behaviour={summary['runs'][variant]['behaviour_pass']}/{len(rows)}")
    print(f"read back: experiments {summary['experiments_read_back']}, items {len(items)}/{n_items}, "
          f"scores {len(scores)}/{4 * len(trace_ids)}")
    if args.out:
        Path(args.out).write_text(json.dumps(summary, indent=2), encoding="utf-8")
    ok = len(summary["experiments_read_back"]) == len(names) and len(items) >= n_items and len(scores) >= 4 * len(trace_ids)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
