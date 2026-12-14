"""Read the demo's traces back from a local Phoenix over its REST API and check them (standard library only).

    python inspect_traces.py --project traced-rag-demo
    python inspect_traces.py --project <name> --expect-traces 7 --expect-spans-per-trace 8   # exit 1 on any failed check

Uses GET /v1/projects/{project}/spans (arize-phoenix 23.0.0). Talks only to a loopback Phoenix.
"""
from __future__ import annotations

import argparse
import json
import sys
from collections import defaultdict
from urllib.parse import quote
from urllib.request import urlopen

from traced_rag.tracing import is_loopback

STAGES = ["rag.route", "rag.retrieve", "rag.rerank", "rag.context", "rag.generate", "rag.claim_gate", "rag.response"]
CONTENT_KEYS = ("input.value", "output.value")


def fetch_spans(base_url: str, project: str) -> list[dict]:
    spans, cursor = [], None
    while True:
        url = f"{base_url}/v1/projects/{quote(project, safe='')}/spans?limit=1000&order=asc"
        if cursor:
            url += f"&cursor={quote(cursor, safe='')}"
        with urlopen(url, timeout=10) as r:
            body = json.load(r)
        spans += body["data"]
        cursor = body.get("next_cursor")
        if not cursor:
            return spans


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--base-url", default="http://127.0.0.1:6006")
    ap.add_argument("--project", default="traced-rag-demo")
    ap.add_argument("--expect-traces", type=int)
    ap.add_argument("--expect-spans-per-trace", type=int)
    ap.add_argument("--expect-content", action="store_true", help="the run used --capture-content")
    args = ap.parse_args()
    if not is_loopback(args.base_url):
        print("refusing a non-loopback Phoenix URL", file=sys.stderr)
        return 2

    spans = fetch_spans(args.base_url, args.project)
    traces: dict[str, list[dict]] = defaultdict(list)
    for s in spans:
        traces[s["context"]["trace_id"]].append(s)

    failures: list[str] = []
    for tid, ss in traces.items():
        ids = {s["context"]["span_id"] for s in ss}
        roots = [s for s in ss if not s.get("parent_id")]
        if len(roots) != 1 or roots[0]["name"] != "rag.query":
            failures.append(f"{tid}: expected one rag.query root, got {[r['name'] for r in roots]}")
        orphans = [s["name"] for s in ss if s.get("parent_id") and s["parent_id"] not in ids]
        if orphans:
            failures.append(f"{tid}: spans whose parent is missing: {orphans}")
        missing = [n for n in STAGES if n not in {s["name"] for s in ss}]
        if missing:
            failures.append(f"{tid}: missing stages {missing}")
        for s in ss:
            if s["span_kind"] in ("UNKNOWN", ""):
                failures.append(f"{tid}: {s['name']} has no openinference.span.kind")
            if s["end_time"] < s["start_time"]:
                failures.append(f"{tid}: {s['name']} ends before it starts")
            has_content = any(k in s["attributes"] for k in CONTENT_KEYS)
            if has_content and not args.expect_content:
                failures.append(f"{tid}: {s['name']} carries content although capture was off")
        if args.expect_spans_per_trace and len(ss) != args.expect_spans_per_trace:
            failures.append(f"{tid}: {len(ss)} spans, expected {args.expect_spans_per_trace}")
    if args.expect_traces is not None and len(traces) != args.expect_traces:
        failures.append(f"{len(traces)} traces, expected {args.expect_traces}")

    rejected = [s for s in spans if s["name"] == "rag.claim_gate" and s["attributes"].get("rag.gate.accepted") is False]
    print(f"Project {args.project}: {len(traces)} traces, {len(spans)} spans")
    for tid, ss in traces.items():
        root = next((s for s in ss if not s.get("parent_id")), ss[0])
        gate = next((s for s in ss if s["name"] == "rag.claim_gate"), None)
        stage = gate["attributes"].get("rag.gate.stage") if gate else "-"
        kinds = ", ".join(f"{s['name'].removeprefix('rag.')}:{s['span_kind']}" for s in sorted(ss, key=lambda x: x["start_time"]) if s is not root)
        print(f"  {tid[:12]}  route={root['attributes'].get('rag.route')}  gate={stage}  [{kinds}]")
    print(f"ClaimGate rejections: {len(rejected)} ({sorted({s['attributes'].get('rag.gate.stage') for s in rejected})})")
    if failures:
        print("FAILED:\n  " + "\n  ".join(failures))
        return 1
    print("All trace checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
