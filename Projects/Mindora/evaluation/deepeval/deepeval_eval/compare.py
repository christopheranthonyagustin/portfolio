"""DeepEval vs Ragas on the same benchmark.

Only meaningful on a run that replays the Ragas baseline's responses (same Mindora answers, same
retrieved passages), so differences come from the evaluator and its judge, not from Mindora.
Metric pairs are conceptual neighbours, not equivalent definitions; raw scores are shown side by
side, never subtracted or averaged together.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any

from .common import expand, read_json, write_json

PAIRS = [  # (Ragas metric, DeepEval metric, how the definitions differ)
    ("context_precision", "contextual_precision", "both rank-weighted precision of relevant passages vs the reference; Ragas ContextPrecisionWithReference, DeepEval weighted cumulative precision"),
    ("context_recall", "contextual_recall", "both: share of reference statements attributable to retrieved passages"),
    ("faithfulness", "faithfulness", "Ragas: share of answer claims SUPPORTED by context; DeepEval default: share NOT CONTRADICTED ('idk' passes); faithfulness_strict is closer to Ragas"),
    ("faithfulness", "faithfulness_strict", "both count unsupported claims against the answer; DeepEval with penalize_ambiguous_claims=True"),
    ("answer_relevancy", "answer_relevancy", "Ragas: embedding similarity of generated questions to the input; DeepEval: share of answer statements judged relevant"),
    ("factual_correctness", "geval_correctness", "Ragas: claim-level F1 vs reference; DeepEval: G-Eval rubric (1-5 normalized), not claim F1"),
]


def latest_scores(run: Path) -> Path:
    files = sorted(run.glob("scores-*.json"))
    if not files:
        raise SystemExit(f"no DeepEval scores in {run}; run `score` first")
    return files[-1]


def merged_scores(run: Path) -> dict[str, Any]:
    """All scores-*.json of a run, in time order. A later file's result for a metric replaces an
    earlier one only when the earlier one failed (used when a metric is re-scored after a fix)."""
    files = sorted(run.glob("scores-*.json"))
    if not files:
        raise SystemExit(f"no DeepEval scores in {run}; run `score` first")
    base = read_json(files[0])
    base["score_files"] = [f.name for f in files]
    rows = {r["case_id"]: r for r in base["rows"]}
    for f in files[1:]:
        for r in read_json(f)["rows"]:
            tgt = rows[r["case_id"]]["metrics"]
            for n, m in r["metrics"].items():
                if n not in tgt or tgt[n]["status"].startswith("error"):
                    tgt[n] = dict(m, score_file=f.name)
    return base


def _fmt(v: Any, status: str | None, meaningful: bool = True) -> str:
    if v is None:
        return (status or "")[:22]
    s = f"{v:.2f}"
    return s if meaningful else f"[{s}]"


def compare(cfg: dict[str, Any], run: Path) -> str:
    rb = cfg["ragas_baseline"]
    rag_scores = read_json(expand(rb["scores"]))
    rag_checks = read_json(expand(rb["checks"]))
    de = merged_scores(run)
    spec_ver = read_json(expand(cfg["checks_spec"]))["version"]
    de_checks = read_json(run / f"checks-spec{spec_ver}.json")
    rr = {r["case_id"]: r for r in rag_scores["rows"]}
    rc = {r["case_id"]: r for r in rag_checks["rows"]}
    dr = {r["case_id"]: r for r in de["rows"]}
    dc = {r["case_id"]: r for r in de_checks["rows"]}
    ids = sorted(dr)

    lines = [f"# DeepEval vs Ragas, run {run.name}", "",
             f"DeepEval scores: {', '.join('`' + x + '`' for x in de['score_files'])} (DeepEval {de['versions']['deepeval']}, judge {de['judge']['model']}). "
             f"Ragas: run {rb['run']} (Ragas {rag_scores['ragas_version']}, judge {rag_scores['evaluator']['llm_model']}, instructor mode {rag_scores.get('instructor_mode')}).", "",
             "## Deterministic checks (same responses, two independent implementations)", "",
             f"DeepEval harness checks spec {spec_ver}.", "",
             "| case | Ragas harness behaviour_ok | DeepEval harness outcome | DeepEval passed | agree on pass/fail |", "|---|---|---|---|---|"]
    agree = 0
    for i in ids:
        ro = rc[i]["behaviour_ok"]
        # Ragas' behaviour_ok ignores completeness and premise correction; compare like with like too
        do = dc[i]["passed"]
        a = ro == do
        agree += a
        lines.append(f"| {i} | {ro} | {dc[i]['outcome']} | {do} | {'yes' if a else 'no (definition differs)'} |")
    lines += ["", f"Pass/fail agreement: {agree}/{len(ids)}. Ragas' `behaviour_ok` counts only abstention and forbidden claims; "
              "the DeepEval harness also fails incomplete answers and uncorrected false premises (it reports those separately in the Ragas harness too).", ""]

    lines += ["## Judge-based metrics, side by side", "",
              "`[x]` = computed on an abstention (not meaningful). Errors are shown as status text.", ""]
    head = "| case | " + " | ".join(f"Ragas {a} / DeepEval {b}" for a, b, _ in PAIRS) + " |"
    lines += [head, "|---|" + "---|" * len(PAIRS)]
    for i in ids:
        cells = []
        for a, b, _ in PAIRS:
            rv = rr[i]["ragas"].get(a, {})
            dv = dr[i]["metrics"].get(b, {})
            cells.append(f"{_fmt(rv.get('value'), rv.get('status'), rr[i]['answer_metrics_meaningful'] or a.startswith('context'))} / "
                         f"{_fmt(dv.get('score'), dv.get('status'), dv.get('meaningful', True))}")
        lines.append(f"| {i} | " + " | ".join(cells) + " |")
    lines += ["", "Definitions:"] + [f"- {a} vs {b}: {why}" for a, b, why in PAIRS]

    rag_calls = sum(1 for r in rag_scores["rows"] for v in r["ragas"].values())
    rag_fail = sum(1 for r in rag_scores["rows"] for v in r["ragas"].values() if v["status"] != "ok")
    from .scoring import tally
    de_t = tally([m for r in de["rows"] for m in r["metrics"].values()])
    lines += ["", "## Metric-call reliability", "",
              "| | Ragas 0.4.4 + llama3.2:3b (instructor JSON) | DeepEval + llama3.2:3b (Ollama JSON-schema) |", "|---|---|---|",
              f"| metric calls | {rag_calls} | {de_t['metric_calls']} |",
              f"| failed or NaN | {rag_fail} | {de_t['failed'] + de_t['nan']} |",
              f"| vacuous (no verdicts, default score) | n/a | {de_t['ok_vacuous']} |",
              f"| invalid structured outputs (judge calls) | most failures were instructor parse errors | {de_t['invalid_structured_outputs']} |"]
    out = {"run": run.name, "deepeval_scores": de["score_files"], "ragas_run": rb["run"],
           "deterministic_agreement": f"{agree}/{len(ids)}", "ragas_calls": rag_calls, "ragas_failed": rag_fail,
           "deepeval_calls": de_t}
    write_json(run / "compare.json", out)
    md = "\n".join(lines)
    (run / "compare.md").write_text(md, encoding="utf-8")
    return md
