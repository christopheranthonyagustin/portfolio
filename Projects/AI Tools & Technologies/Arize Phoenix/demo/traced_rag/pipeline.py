"""A tiny, fully deterministic RAG pipeline traced with OpenTelemetry + OpenInference.

It mirrors the shape of Mindora's query path (route, retrieve, fuse/rerank, assemble context, generate, claim gate,
respond) without any model, database or network dependency, so the tracing approach can be studied and tested in
isolation. All documents are invented (the "Orion" project does not exist).
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field

from opentelemetry import trace
from opentelemetry.trace import Status, StatusCode

from .redaction import redact

TRACER_NAME = "traced_rag.demo"
KIND = "openinference.span.kind"


@dataclass(frozen=True)
class Doc:
    id: str
    title: str
    text: str
    status: str = "current"


CORPUS = [
    Doc("policy", "Orion remote access policy", "All Orion employees may access the corporate VPN from personal devices. "
        "Contractors may access the VPN only with written approval from the security officer, and never from personal devices."),
    Doc("budget", "Orion budget", "The approved Orion budget is USD 250,000 for fiscal year 2026, approved by the finance committee."),
    Doc("api-v1", "Orion API specification v1", "The public API rate limit is 100 requests per minute per key.", status="superseded"),
    Doc("api-v2", "Orion API specification v2", "Current version; supersedes v1. The public API rate limit is 500 requests per minute per key."),
    Doc("kickoff", "Orion kickoff update", "The Orion kickoff meeting was moved from 2026-03-01 to 2026-03-15."),
]

STOP = {"the", "a", "an", "is", "are", "what", "who", "when", "which", "does", "do", "may", "can", "of", "on", "to", "from",
        "for", "and", "in", "it", "orion"}


@dataclass
class Settings:
    capture_content: bool = False  # export question, passages and answer text (synthetic data only)
    max_chars: int = 1000
    top_k: int = 3


@dataclass
class Answer:
    text: str
    grounded: bool
    citations: list[str] = field(default_factory=list)
    gate_stage: str = ""


def terms(text: str) -> list[str]:
    return [t for t in re.findall(r"[a-z0-9]+", text.lower()) if t not in STOP and len(t) > 2]


class Pipeline:
    """route -> retrieve -> rerank -> context -> generate -> claim gate -> respond. `generator` is injectable so tests can
    simulate a model that writes a wrong claim."""

    def __init__(self, settings: Settings | None = None, generator=None, corpus: list[Doc] | None = None):
        self.s = settings or Settings()
        self.generate_fn = generator or self.extractive_generator
        self.corpus = corpus or CORPUS
        self.tracer = trace.get_tracer(TRACER_NAME)

    # -- content helpers: nothing leaves the process unless capture is on, and then only redacted and truncated --
    def _content(self, span, key: str, text: str) -> None:
        if self.s.capture_content and text:
            span.set_attribute(key, redact(text)[: self.s.max_chars])

    def ask(self, question: str) -> Answer:
        with self.tracer.start_as_current_span("rag.query") as root:
            root.set_attribute(KIND, "CHAIN")
            self._content(root, "input.value", question)
            try:
                route = self.route(question)
                hits = self.retrieve(question)
                ranked = self.rerank(question, hits)
                context = self.assemble(ranked)
                draft = self.generate(question, context)
                answer = self.claim_gate(draft, context)
                answer = self.respond(answer, ranked)
                root.set_attribute("rag.route", route)
                root.set_attribute("rag.answer.grounded", answer.grounded)
                root.set_attribute("rag.answer.gate_stage", answer.gate_stage)
                self._content(root, "output.value", answer.text)
                root.set_status(Status(StatusCode.OK))
                return answer
            except Exception as e:  # recorded with a redacted message, then re-raised
                root.set_status(Status(StatusCode.ERROR, redact(str(e))[:200]))
                root.add_event("exception", {"exception.type": type(e).__name__, "exception.message": redact(str(e))[:500]})
                raise

    def route(self, question: str) -> str:
        with self.tracer.start_as_current_span("rag.route") as s:
            s.set_attribute(KIND, "CHAIN")
            route = "direct" if re.search(r"\bv\d\b|specification", question, re.I) else "hybrid"
            s.set_attribute("rag.route.strategy", route)
            return route

    def retrieve(self, question: str) -> list[tuple[Doc, float]]:
        with self.tracer.start_as_current_span("rag.retrieve") as s:
            s.set_attribute(KIND, "RETRIEVER")
            q = set(terms(question))
            scored = [(d, len(q & set(terms(d.title + " " + d.text))) / (len(q) or 1)) for d in self.corpus]
            hits = [(d, round(sc, 3)) for d, sc in sorted(scored, key=lambda x: -x[1]) if sc > 0]
            s.set_attribute("rag.retrieve.candidates", len(hits))
            for i, (d, sc) in enumerate(hits[:10]):
                s.set_attribute(f"retrieval.documents.{i}.document.id", d.id)
                s.set_attribute(f"retrieval.documents.{i}.document.score", sc)
                s.set_attribute(f"retrieval.documents.{i}.document.metadata", f'{{"title": "{d.title}", "status": "{d.status}"}}')
                self._content(s, f"retrieval.documents.{i}.document.content", d.text)
            return hits

    def rerank(self, question: str, hits: list[tuple[Doc, float]]) -> list[tuple[Doc, float]]:
        with self.tracer.start_as_current_span("rag.rerank") as s:
            s.set_attribute(KIND, "RERANKER")
            # Superseded documents sink below current ones with the same score.
            ranked = sorted(hits, key=lambda h: (-h[1], h[0].status == "superseded"))[: self.s.top_k]
            s.set_attribute("reranker.top_k", self.s.top_k)
            s.set_attribute("rag.rerank.dropped", max(0, len(hits) - len(ranked)))
            for i, (d, sc) in enumerate(ranked):
                s.set_attribute(f"reranker.output_documents.{i}.document.id", d.id)
                s.set_attribute(f"reranker.output_documents.{i}.document.score", sc)
            return ranked

    def assemble(self, ranked: list[tuple[Doc, float]]) -> list[Doc]:
        with self.tracer.start_as_current_span("rag.context") as s:
            s.set_attribute(KIND, "CHAIN")
            ctx = [d for d, _ in ranked]
            s.set_attribute("rag.context.passages", len(ctx))
            s.set_attribute("rag.context.chars", sum(len(d.text) for d in ctx))
            return ctx

    @staticmethod
    def extractive_generator(question: str, context: list[Doc]) -> str:
        if not context:
            return ""
        best = context[0]
        sentences = re.split(r"(?<=[.;])\s+", best.text)
        q = set(terms(question))
        pick = max(sentences, key=lambda x: len(q & set(terms(x))))
        return f"{pick.rstrip('.;')} [1]."

    def generate(self, question: str, context: list[Doc]) -> str:
        with self.tracer.start_as_current_span("rag.generate") as s:
            s.set_attribute(KIND, "LLM")
            s.set_attribute("llm.model_name", "extractive-demo")
            s.set_attribute("llm.invocation_parameters", '{"temperature": 0}')
            draft = self.generate_fn(question, context)
            prompt_tokens = sum(len(d.text.split()) for d in context) + len(question.split())
            s.set_attribute("llm.token_count.prompt", prompt_tokens)
            s.set_attribute("llm.token_count.completion", len(draft.split()))
            s.set_attribute("llm.token_count.total", prompt_tokens + len(draft.split()))
            self._content(s, "output.value", draft)
            return draft

    def claim_gate(self, draft: str, context: list[Doc]) -> Answer:
        """Accept a draft only if every figure and every negation it states is backed by a cited passage."""
        with self.tracer.start_as_current_span("rag.claim_gate") as s:
            s.set_attribute(KIND, "GUARDRAIL")
            m = re.search(r"\[(\d+)\]", draft)
            if not draft or not m or int(m.group(1)) > len(context):
                stage, ok = "no-citation", False
            else:
                src = context[int(m.group(1)) - 1].text.lower()
                claim = re.sub(r"\[\d+\]", "", draft).lower()
                figures_ok = all(f in src for f in re.findall(r"\d[\d,.-]*\d|\d", claim))
                negation_ok = ("never" in claim or "not" in claim) <= ("never" in src or "not" in src)
                words_ok = len(set(terms(claim)) - set(terms(src))) <= 1
                ok = figures_ok and negation_ok and words_ok
                stage = "accepted" if ok else ("figure-mismatch" if not figures_ok else "unsupported-wording")
            s.set_attribute("rag.gate.accepted", ok)
            s.set_attribute("rag.gate.stage", stage)
            text = draft if ok else "The demo could not verify an answer from its sources."
            return Answer(text=text, grounded=ok, gate_stage=stage)

    def respond(self, answer: Answer, ranked: list[tuple[Doc, float]]) -> Answer:
        with self.tracer.start_as_current_span("rag.response") as s:
            s.set_attribute(KIND, "GUARDRAIL")
            if answer.grounded and ranked:
                answer.citations = [ranked[0][0].id]
            s.set_attribute("rag.response.citations", len(answer.citations))
            s.set_attribute("rag.response.grounded", answer.grounded)
            return answer
