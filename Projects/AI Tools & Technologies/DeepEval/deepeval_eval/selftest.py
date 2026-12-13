"""Judge reliability: connectivity probes and a hand-labelled self-test with repeats.

A passing connectivity probe or a short self-test is not approval. The judge is approved for a
metric only if, on the hand-labelled items for that metric, every call succeeded, agreement with the
labels is at least `min_agreement` in every repeat, and the verdicts are identical across repeats.
"""
from __future__ import annotations

import asyncio
import statistics
import time
from typing import Any

from pydantic import BaseModel

from . import scoring
from .judge import JudgeCallLog, make_judge


class _Verdict(BaseModel):
    verdict: str
    reason: str


async def connectivity(cfg: dict[str, Any]) -> dict[str, Any]:
    """Official integration first (deepeval.models.OllamaModel, unmodified), then our wrapper."""
    import deepeval_eval  # noqa: F401
    from deepeval.models import OllamaModel

    j = cfg["judge"]
    out: dict[str, Any] = {}
    official = OllamaModel(model=j["model"], base_url=j["base_url"], temperature=0)

    def probe(name, fn):
        t0 = time.monotonic()
        try:
            v = fn()
            out[name] = {"ok": True, "seconds": round(time.monotonic() - t0, 1), "result": str(v)[:200]}
        except Exception as e:
            out[name] = {"ok": False, "seconds": round(time.monotonic() - t0, 1), "error": f"{type(e).__name__}: {str(e)[:200]}"}

    probe("official_text_generation", lambda: official.generate("Reply with the single word: ready")[0])
    probe("official_structured_schema", lambda: official.generate(
        'Is "the sky is green" true? Answer with verdict "yes" or "no" and a short reason.', schema=_Verdict)[0])
    t0 = time.monotonic()
    try:
        v = await official.a_generate('Return verdict "yes" and reason "ok".', schema=_Verdict)
        out["official_async_schema"] = {"ok": True, "seconds": round(time.monotonic() - t0, 1), "result": str(v[0])[:200]}
    except Exception as e:
        out["official_async_schema"] = {"ok": False, "error": f"{type(e).__name__}: {str(e)[:200]}"}
    # concurrency: two async calls at once, as DeepEval does inside a metric
    t0 = time.monotonic()
    try:
        rs = await asyncio.gather(*[official.a_generate(f'Return verdict "yes" and reason "call {i}".', schema=_Verdict) for i in range(2)])
        out["official_async_concurrent_2"] = {"ok": True, "seconds": round(time.monotonic() - t0, 1), "result": [str(r[0])[:80] for r in rs]}
    except Exception as e:
        out["official_async_concurrent_2"] = {"ok": False, "error": f"{type(e).__name__}: {str(e)[:200]}"}
    # free-text JSON without schema: does the model produce parseable JSON unaided?
    probe("unconstrained_json", lambda: __import__("json").loads(official.generate(
        'Return only JSON: {"verdict": "yes", "reason": "<short>"} for: Is water wet?')[0]))
    return out


def _resolve(item: dict[str, Any], ctx: dict[str, str]) -> dict[str, Any]:
    f = dict(user_input=item["input"], actual_output=item.get("actual_output", ""))
    if "expected_output" in item:
        f["expected_output"] = item["expected_output"]
    if "retrieval_context" in item:
        f["retrieval_context"] = [ctx[k] for k in item["retrieval_context"]]
    if "context" in item:
        f["context"] = [ctx[k] for k in item["context"]]
    return f


async def run_selftest(cfg: dict[str, Any], ds: dict[str, Any], repeats: int = 3,
                       metrics: list[str] | None = None, min_agreement: float = 0.9,
                       as_metric: dict[str, str] | None = None, min_labelled: int = 8) -> dict[str, Any]:
    log = JudgeCallLog()
    judge = make_judge(cfg, log)
    thr = cfg["judge"].get("threshold", 0.5)
    items = [i for i in ds["items"] if not metrics or i["metric"] in metrics]
    if as_metric:  # same hand-labelled items, scored by a variant of the metric
        items = [dict(i, metric=as_metric.get(i["metric"], i["metric"])) for i in items]
    rows = []
    started = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    for rep in range(repeats):
        for it in items:
            res = await scoring.measure(it["metric"], judge, _resolve(it, ds["contexts"]),
                                        cfg["judge"].get("metric_timeout_s", 900), thr)
            score = res.get("score")
            verdict = None if score is None else ("pass" if score >= thr else "fail")
            if "label" in it:
                correct = None if verdict is None else verdict == it["label"]
            else:
                lo, hi = it["expected_interval"]
                correct = None if score is None else lo <= score <= hi
            rows.append({"repeat": rep + 1, "id": it["id"], "metric": it["metric"], "kind": it["kind"],
                         "label": it.get("label"), "expected_interval": it.get("expected_interval"),
                         "score": score, "verdict": verdict, "correct": correct, "status": res["status"],
                         "seconds": res["seconds"], "judge_calls": res["judge_calls"],
                         "judge_invalid_outputs": res["judge_invalid_outputs"], "reason": res.get("reason"),
                         "evidence": res.get("evidence")})
            print(f"rep {rep + 1} {it['id']:4} {it['metric']:22} {res['status'][:40]:40} score={score} "
                  f"verdict={verdict} label={it.get('label', it.get('expected_interval'))} correct={correct}", flush=True)
    return {"dataset": ds["id"], "dataset_version": ds["version"], "judge": judge.config,
            "repeats": repeats, "threshold": thr, "min_agreement": min_agreement, "started_utc": started,
            "finished_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "min_labelled_items": min_labelled, "rows": rows, "judge_calls": log.summary(),
            "summary": summarize(rows, repeats, min_agreement, min_labelled)}


def summarize(rows: list[dict[str, Any]], repeats: int, min_agreement: float, min_labelled: int = 8) -> dict[str, Any]:
    out: dict[str, Any] = {}
    for m in sorted({r["metric"] for r in rows}):
        mr = [r for r in rows if r["metric"] == m]
        labelled = [r for r in mr if r["label"]]
        per_rep = []
        for k in range(1, repeats + 1):
            lr = [r for r in labelled if r["repeat"] == k]
            ok = sum(1 for r in lr if r["correct"] is True)
            per_rep.append(round(ok / len(lr), 3) if lr else None)
        # repeatability: same verdict (and score) for an item in every repeat
        ids = sorted({r["id"] for r in mr})
        same_verdict = sum(1 for i in ids if len({r["verdict"] for r in mr if r["id"] == i}) == 1)
        same_score = sum(1 for i in ids if len({r["score"] for r in mr if r["id"] == i}) == 1)
        spreads = []
        for i in ids:
            vals = [r["score"] for r in mr if r["id"] == i and r["score"] is not None]
            if len(vals) > 1:
                spreads.append(statistics.pstdev(vals))
        failed = sum(1 for r in mr if r["status"].startswith("error"))
        wrong = [f"{r['id']}#{r['repeat']}" for r in labelled if r["correct"] is False]
        amb = [r for r in mr if not r["label"]]
        n_labelled = len({r["id"] for r in labelled})
        approved = (n_labelled >= min_labelled and failed == 0 and all(a is not None and a >= min_agreement for a in per_rep)
                    and same_verdict == len(ids))
        out[m] = {"items": len(ids), "labelled_items": len({r['id'] for r in labelled}),
                  "metric_calls": len(mr), "failed_calls": failed,
                  "vacuous_scores": sum(1 for r in mr if r["status"] == "ok-vacuous"),
                  "invalid_structured_outputs": sum(r["judge_invalid_outputs"] for r in mr),
                  "agreement_per_repeat": per_rep, "incorrect_verdicts": wrong,
                  "ambiguous_in_interval": [f"{r['id']}#{r['repeat']}:{r['correct']}" for r in amb],
                  "repeatable_verdicts": f"{same_verdict}/{len(ids)}", "identical_scores": f"{same_score}/{len(ids)}",
                  "max_score_stdev": round(max(spreads), 4) if spreads else 0.0,
                  "approved": approved}
    allr = [r for r in rows if r["label"]]
    out["_overall"] = {"labelled_calls": len(allr), "correct": sum(1 for r in allr if r["correct"] is True),
                       "incorrect": sum(1 for r in allr if r["correct"] is False),
                       "no_verdict": sum(1 for r in allr if r["correct"] is None),
                       "agreement": round(sum(1 for r in allr if r["correct"] is True) / len(allr), 3) if allr else None,
                       "approved_metrics": [m for m, v in out.items() if not m.startswith("_") and v["approved"]]}
    return out
