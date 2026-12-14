"""Run the demo questions, optionally tracing them into a local Langfuse.

    python run_demo.py                                  # no tracing, bundled prompt (default)
    python run_demo.py --trace                          # trace to $LANGFUSE_HOST, metadata only
    python run_demo.py --trace --capture-content        # also question, prompt, passages and answer (synthetic data)
    python run_demo.py --trace --managed-prompt         # fetch prompt 'orion-answer' (label production) from Langfuse
Keys come from LANGFUSE_PUBLIC_KEY / LANGFUSE_SECRET_KEY (scripts/langfuse-env.ps1 sets them). Writes the trace ids
of the run to --out (JSON) so inspect_traces.py can read them back.
"""
from __future__ import annotations

import argparse
import json
import os
import uuid

from opentelemetry import trace

from traced_rag import prompts, tracing
from traced_rag.langfuse_api import LangfuseClient
from traced_rag.pipeline import Pipeline, Settings

QUESTIONS = [
    "Can contractors access the Orion VPN from personal devices?",
    "What is the Orion public API rate limit in specification v2?",
    "When is the Orion kickoff meeting?",
    "What is the approved Orion budget?",
    "Who is the Orion security officer?",
]


def wrong_figures(question, context):
    """A 'model' that misreads figures, to show a claim-gate rejection in the trace."""
    return Pipeline.extractive_generator(question, context).replace("500", "5000").replace("250,000", "2.5 million")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--trace", action="store_true")
    ap.add_argument("--host", default=os.environ.get("LANGFUSE_HOST", tracing.DEFAULT_HOST))
    ap.add_argument("--capture-content", action="store_true")
    ap.add_argument("--managed-prompt", action="store_true")
    ap.add_argument("--session", default=f"demo-{uuid.uuid4().hex[:8]}")
    ap.add_argument("--out", default="")
    args = ap.parse_args()
    pk, sk = os.environ.get("LANGFUSE_PUBLIC_KEY", ""), os.environ.get("LANGFUSE_SECRET_KEY", "")
    provider = tracing.start(args.trace, args.host, pk, sk)
    if provider:
        trace.set_tracer_provider(provider)
    client = LangfuseClient(args.host, pk, sk) if args.managed_prompt else None
    prompt = prompts.load(client)
    print(f"prompt: {prompt.name} v{prompt.version} ({prompt.source}); session: {args.session}")
    results = []
    try:
        settings = Settings(capture_content=args.capture_content)
        good = Pipeline(settings, prompt=prompt)
        bad = Pipeline(settings, generator=wrong_figures, prompt=prompt)
        runs = [(good, q, "extractive") for q in QUESTIONS] + [(bad, q, "wrong-figures") for q in (QUESTIONS[1], QUESTIONS[3])]
        for pipeline, q, variant in runs:
            with tracing.TraceAttributes(session_id=args.session, user_id="demo-user", tags=["orion-demo", variant],
                                         trace_name="orion-question", release="demo-1.0.0"):
                a = pipeline.ask(q)
            results.append({"question": q, "variant": variant, "trace_id": a.trace_id, "grounded": a.grounded,
                            "gate_stage": a.gate_stage, "citations": a.citations, "text": a.text})
            print(f"{'OK ' if a.grounded else '-- '} [{variant}] {q}\n    {a.text} ({a.gate_stage}) trace={a.trace_id}")
    finally:
        tracing.stop(provider)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump({"session": args.session, "prompt": [prompt.name, prompt.version, prompt.source], "results": results}, f, indent=2)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
