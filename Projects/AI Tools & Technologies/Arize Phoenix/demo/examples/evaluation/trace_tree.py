"""Print the span tree of one traced question from the local Phoenix (2026-12-14).

    .venv\\Scripts\\python.exe -I scripts\\trace_tree.py <project> "<question>" [run-stamp]

Shows each span with its OpenInference kind, duration and the attributes that explain the decision. Text attributes are
cut to 160 characters; nothing is written anywhere.
"""
from __future__ import annotations

import sys
from datetime import datetime

import pandas as pd
from phoenix.client import Client

KEYS = {
    "mindora.query": ["answer"], "mindora.route": ["route"], "mindora.retrieve": ["retrieval", "grade"],
    "mindora.retrieve.lexical": ["retrieval"], "mindora.retrieve.embed_query": ["retrieval"], "mindora.retrieve.dense": ["retrieval"],
    "mindora.retrieve.fusion": ["fusion"], "mindora.retrieve.rerank": ["rerank"], "mindora.context": ["context", "answerability"],
    "mindora.llm.generate": ["llm"], "mindora.llm.regenerate": ["llm"], "mindora.claim_gate": ["gate"], "mindora.response": ["response"],
}


def short(v, n=160):
    s = str(v)
    return s if len(s) <= n else s[:n] + "..."


def main() -> int:
    project, question = sys.argv[1], sys.argv[2]
    df = Client(base_url="http://127.0.0.1:6006").spans.get_spans_dataframe(project_identifier=project, limit=20000)
    if len(sys.argv) > 3:
        df = df[df["start_time"] >= pd.Timestamp(datetime.strptime(sys.argv[3], "%Y%m%dT%H%M%SZ"), tz="UTC")]
    df = df.assign(ms=(df["end_time"] - df["start_time"]).dt.total_seconds() * 1000)
    roots = df[(df["name"] == "mindora.query") & (df["attributes.input.value"] == question)].sort_values("start_time")
    if roots.empty:
        print("no trace for that question")
        return 1
    root = roots.iloc[0]
    spans = df[df["context.trace_id"] == root["context.trace_id"]].copy()
    children = {}
    for _, s in spans.sort_values("start_time").iterrows():
        children.setdefault(s["parent_id"], []).append(s)

    def walk(s, depth):
        attrs = s["attributes.mindora"] if isinstance(s["attributes.mindora"], dict) else {}
        extra = {k: attrs[k] for k in KEYS.get(s["name"], []) if k in attrs}
        if s["span_kind"] == "LLM":
            extra["tokens"] = (s.get("attributes.llm.token_count.prompt"), s.get("attributes.llm.token_count.completion"))
        if s["name"] == "mindora.claim_gate" and "gate" in extra:
            g = dict(extra["gate"])
            g["claim"] = [{"status": c.get("status"), "evidence": c.get("evidence"), "issues": c.get("issues")} for c in g.get("claim") or []]
            extra["gate"] = g
        status = "" if s["status_code"] in ("OK", "UNSET") else f" [{s['status_code']}: {s['status_message']}]"
        print(f"{'  ' * depth}{s['name']} ({s['span_kind']}) {s['ms']:.1f} ms{status}")
        for k, v in extra.items():
            print(f"{'  ' * depth}    {k}: {short(v, 400)}")
        for c in children.get(s["context.span_id"], []):
            walk(c, depth + 1)

    print(f"trace {root['context.trace_id']}  question: {question}")
    walk(root, 0)
    print(f"answer: {short(root.get('attributes.output.value'), 400)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
