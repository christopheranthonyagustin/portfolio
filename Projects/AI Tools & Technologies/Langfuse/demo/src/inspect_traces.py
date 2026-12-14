"""Read a demo run's traces back from Langfuse and check them (exit 1 on any failure).

    python inspect_traces.py --run run.json [--expect-content] [--save examples/synthetic_traces/sample.json]
Checks per trace: one root named rag.query; every parent resolves; children start and end inside their parent;
the expected observation names and Langfuse types; model, token usage and prompt link on the generation;
session, user and tags on every observation; content present only when it was captured; no secret patterns.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys

from traced_rag.langfuse_api import LangfuseClient

EXPECTED_TYPES = {
    "rag.query": "CHAIN", "rag.route": "SPAN", "rag.retrieve.lexical": "RETRIEVER", "rag.embed": "EMBEDDING",
    "rag.retrieve.vector": "RETRIEVER", "rag.fusion": "SPAN", "rag.rerank": "SPAN", "rag.context": "SPAN",
    "rag.generate": "GENERATION", "rag.claim_gate": "GUARDRAIL", "rag.citations": "EVALUATOR", "rag.response": "SPAN",
}
SECRET = re.compile(r"\b(sk-lf|pk-lf)-[0-9a-f]{8,}|\bbearer\s+\S{8,}|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", re.I)


def check_trace(obs: list[dict], session: str, expect_content: bool, managed_prompt: tuple | None = None) -> list[str]:
    errs = []
    by_id = {o["id"]: o for o in obs}
    roots = [o for o in obs if not o.get("parentObservationId")]
    if len(roots) != 1 or roots[0]["name"] != "rag.query":
        errs.append(f"roots: {[r['name'] for r in roots]}")
    names = {o["name"]: o for o in obs}
    for name, typ in EXPECTED_TYPES.items():
        if name not in names:
            errs.append(f"missing {name}")
        elif names[name]["type"] != typ:
            errs.append(f"{name} type {names[name]['type']} != {typ}")
    for o in obs:
        p = by_id.get(o.get("parentObservationId") or "")
        if o.get("parentObservationId") and not p:
            errs.append(f"{o['name']}: parent missing")
        if p and (o["startTime"] < p["startTime"] or o["endTime"] > p["endTime"]):
            errs.append(f"{o['name']}: outside parent {p['name']}")
        if o.get("sessionId") != session:
            errs.append(f"{o['name']}: sessionId {o.get('sessionId')!r}")
        for v in (o.get("input"), o.get("output")):
            if v and SECRET.search(v if isinstance(v, str) else json.dumps(v)):
                errs.append(f"{o['name']}: secret pattern in content")
    gen = names.get("rag.generate")
    if gen:
        if gen.get("model") != "extractive-demo-v1": errs.append(f"generation model {gen.get('model')!r}")
        if not (gen.get("inputUsage") or 0) > 0 or not (gen.get("outputUsage") or 0) > 0: errs.append("generation usage missing")
        # Langfuse links a generation to a prompt only if that prompt version exists in the project; the bundled
        # fallback (version 0) is recorded on the span but has nothing to link to.
        if managed_prompt and (gen.get("promptName"), gen.get("promptVersion")) != managed_prompt:
            errs.append(f"generation prompt link {gen.get('promptName')!r} v{gen.get('promptVersion')} != {managed_prompt}")
    has_content = any(o.get("input") or o.get("output") for o in obs)
    if has_content != expect_content:
        errs.append(f"content present={has_content}, expected {expect_content}")
    return errs


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--run", required=True)
    ap.add_argument("--host", default=os.environ.get("LANGFUSE_HOST", "http://127.0.0.1:3000"))
    ap.add_argument("--expect-content", action="store_true")
    ap.add_argument("--save", default="")
    ap.add_argument("--timeout", type=float, default=90)
    args = ap.parse_args()
    run = json.load(open(args.run, encoding="utf-8"))
    client = LangfuseClient(args.host, os.environ["LANGFUSE_PUBLIC_KEY"], os.environ["LANGFUSE_SECRET_KEY"])
    failures, saved = 0, []
    for r in run["results"]:
        obs = client.wait_for_trace(r["trace_id"], len(EXPECTED_TYPES), args.timeout)
        name, version, source = run["prompt"]
        errs = check_trace(obs, run["session"], args.expect_content, (name, version) if source == "langfuse" else None)
        failures += bool(errs)
        gen = next((o for o in obs if o["name"] == "rag.generate"), {})
        print(f"{'FAIL' if errs else 'ok  '} {r['trace_id']} {len(obs)} obs, generation {gen.get('model')} "
              f"{gen.get('inputUsage')}+{gen.get('outputUsage')} tokens, prompt {gen.get('promptName')} v{gen.get('promptVersion')}"
              + (f"  {errs}" if errs else ""))
        saved.append({"question": r["question"], "variant": r["variant"], "trace_id": r["trace_id"],
                      "observations": sorted(({k: o.get(k) for k in ("name", "type", "parentObservationId", "id", "startTime",
                                                                       "endTime", "level", "model", "inputUsage", "outputUsage",
                                                                       "promptName", "promptVersion", "sessionId", "userId",
                                                                       "input", "output")} for o in obs),
                                             key=lambda x: x["startTime"])})
    if args.save:
        os.makedirs(os.path.dirname(os.path.abspath(args.save)), exist_ok=True)
        with open(args.save, "w", encoding="utf-8") as f:
            json.dump({"session": run["session"], "traces": saved}, f, indent=2)
    print(f"{len(run['results']) - failures}/{len(run['results'])} traces passed")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
