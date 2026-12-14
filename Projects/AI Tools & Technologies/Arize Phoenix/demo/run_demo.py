"""Run the demo questions, optionally exporting traces to a local Phoenix.

    python run_demo.py                 # no tracing (default)
    python run_demo.py --trace         # export to http://127.0.0.1:6006/v1/traces, metadata only
    python run_demo.py --trace --capture-content   # also question, passages and answers (synthetic data only)
"""
from __future__ import annotations

import argparse

from opentelemetry import trace

from traced_rag import tracing
from traced_rag.pipeline import Pipeline, Settings

QUESTIONS = [
    "Can contractors access the Orion VPN from personal devices?",
    "What is the Orion public API rate limit in specification v2?",
    "When is the Orion kickoff meeting?",
    "What is the approved Orion budget?",
    "Who is the Orion security officer?",
]


def wrong_figures(question, context):
    """A 'model' that misreads figures, to show a ClaimGate rejection in the trace."""
    return Pipeline.extractive_generator(question, context).replace("500", "5000").replace("250,000", "2.5 million")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--trace", action="store_true")
    ap.add_argument("--endpoint", default=tracing.DEFAULT_ENDPOINT)
    ap.add_argument("--project", default="traced-rag-demo")
    ap.add_argument("--capture-content", action="store_true")
    args = ap.parse_args()
    provider = tracing.start(args.trace, args.endpoint, args.project)
    if provider:
        trace.set_tracer_provider(provider)
    try:
        good = Pipeline(Settings(capture_content=args.capture_content))
        bad = Pipeline(Settings(capture_content=args.capture_content), generator=wrong_figures)
        for q in QUESTIONS:
            a = good.ask(q)
            print(f"{'OK ' if a.grounded else '-- '} {q}\n    {a.text} ({a.gate_stage})")
        for q in QUESTIONS[1:2] + QUESTIONS[3:4]:
            a = bad.ask(q)
            print(f"{'OK ' if a.grounded else '-- '} [wrong-figure model] {q}\n    {a.text} ({a.gate_stage})")
    finally:
        tracing.stop(provider)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
