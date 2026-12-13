"""Ragas 0.4.4 judge: model setup, metrics, self-test. Scores are diagnostic until a judge has been
validated against hand labels (see README, 'Lessons learned')."""
from __future__ import annotations

import math
import time
from typing import Any

ALL_METRICS = ["context_precision", "context_recall", "faithfulness", "answer_relevancy", "factual_correctness"]
ANSWER_METRICS = {"faithfulness", "answer_relevancy", "factual_correctness"}


def make_evaluator(ev: dict[str, Any]):
    """LLM and embeddings through an OpenAI-compatible endpoint (Ollama locally). No paid fallback."""
    import instructor
    from openai import AsyncOpenAI
    from ragas.embeddings import OpenAIEmbeddings
    from ragas.llms import llm_factory

    client = AsyncOpenAI(base_url=ev["base_url"], api_key=ev.get("api_key", "local"),
                         timeout=ev.get("timeout_s", 600), max_retries=1)
    mode = getattr(instructor.Mode, ev["instructor_mode"]) if ev.get("instructor_mode") else None
    llm = llm_factory(ev["llm_model"], provider="openai", client=client, mode=mode,
                      temperature=ev.get("temperature", 0.0), max_tokens=ev.get("max_tokens", 2048))
    emb = OpenAIEmbeddings(client=client, model=ev["embedding_model"])
    return llm, emb


def make_metrics(names: list[str], llm, emb) -> dict:
    from ragas.metrics.collections import (AnswerRelevancy, ContextPrecisionWithReference, ContextRecall,
                                           FactualCorrectness, Faithfulness)
    factories = {
        "context_precision": lambda: ContextPrecisionWithReference(llm=llm),
        "context_recall": lambda: ContextRecall(llm=llm),
        "faithfulness": lambda: Faithfulness(llm=llm),
        "answer_relevancy": lambda: AnswerRelevancy(llm=llm, embeddings=emb),
        "factual_correctness": lambda: FactualCorrectness(llm=llm, mode="f1"),
    }
    return {n: factories[n]() for n in names}


async def score_one(name: str, metric, case: dict, r) -> dict:
    kwargs = {
        "context_precision": dict(user_input=case["user_input"], reference=case["reference"], retrieved_contexts=r.retrieved_contexts),
        "context_recall": dict(user_input=case["user_input"], retrieved_contexts=r.retrieved_contexts, reference=case["reference"]),
        "faithfulness": dict(user_input=case["user_input"], response=r.response, retrieved_contexts=r.retrieved_contexts),
        "answer_relevancy": dict(user_input=case["user_input"], response=r.response),
        "factual_correctness": dict(response=r.response, reference=case["reference"]),
    }[name]
    if "retrieved_contexts" in kwargs and not kwargs["retrieved_contexts"]:
        return {"value": None, "status": "skipped: no retrieved contexts"}
    t0 = time.monotonic()
    try:
        res = await metric.ascore(**kwargs)
        v = res.value
        ok = isinstance(v, (int, float)) and not math.isnan(v)
        return {"value": v if ok else None, "status": "ok" if ok else "nan", "seconds": round(time.monotonic() - t0, 1),
                "reason": (getattr(res, "reason", None) or "")[:400] or None}
    except Exception as e:  # recorded per call, never hidden
        return {"value": None, "status": f"error: {type(e).__name__}: {str(e)[:300]}", "seconds": round(time.monotonic() - t0, 1)}


def summarize(rows: list[dict], names: list[str]) -> dict:
    """Answer metrics only over cases the application answered: an abstention that lists source
    excerpts would otherwise score as perfectly faithful."""
    s: dict[str, Any] = {"cases": len(rows)}
    for n in names:
        pool = [r for r in rows if n not in ANSWER_METRICS or r["answer_metrics_meaningful"]]
        vals = [r["ragas"][n]["value"] for r in pool if r["ragas"][n]["value"] is not None]
        s[n] = {"mean": round(sum(vals) / len(vals), 3) if vals else None, "scored": len(vals),
                "eligible": len(pool), "failed": sum(1 for r in pool if r["ragas"][n]["status"] != "ok")}
    s["metric_calls_failed"] = sum(1 for r in rows for v in r["ragas"].values() if v["status"] != "ok")
    s["metric_calls_total"] = sum(len(r["ragas"]) for r in rows)
    return s


async def selftest(ev: dict[str, Any]) -> dict[str, Any]:
    """Three controls with known answers. Passing is necessary, not sufficient, to trust a judge."""
    from ragas.metrics.collections import ContextPrecisionWithReference, Faithfulness
    llm, _ = make_evaluator(ev)
    ctx = ["The approved budget for the Orion project is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28."]
    out: dict[str, Any] = {"instructor_mode": ev.get("instructor_mode") or "ragas default"}

    async def run(label, coro, want):
        t0 = time.monotonic()
        try:
            v = (await coro).value
            out[label] = {"value": v, "expected": want, "ok": v is not None and abs(v - want) < 0.25,
                          "seconds": round(time.monotonic() - t0, 1)}
        except Exception as e:
            out[label] = {"value": None, "expected": want, "ok": False, "error": f"{type(e).__name__}: {str(e)[:200]}"}

    await run("context_precision_relevant", ContextPrecisionWithReference(llm=llm).ascore(
        user_input="What is the Orion budget?", reference="USD 250,000", retrieved_contexts=ctx), 1.0)
    f = Faithfulness(llm=llm)
    await run("faithfulness_supported", f.ascore(user_input="What is the Orion budget?",
              response="The Orion budget is USD 250,000, approved by the finance committee.", retrieved_contexts=ctx), 1.0)
    await run("faithfulness_unsupported", f.ascore(user_input="What is the Orion budget?",
              response="The Orion budget is USD 10 million, approved by the CEO.", retrieved_contexts=ctx), 0.0)
    out["passed"] = all(v["ok"] for k, v in out.items() if isinstance(v, dict))
    return out
