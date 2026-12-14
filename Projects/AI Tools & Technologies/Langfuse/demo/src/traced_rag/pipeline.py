"""A small, deterministic RAG pipeline traced with plain OpenTelemetry for Langfuse.

It has the same shape as Mindora's query path (route, lexical and vector retrieval, embedding, fusion, rerank, context,
generation, claim verification, citation validation, response) but no model, database or network dependency, so the
Langfuse integration can be studied and tested in isolation. All documents are invented ("Orion" does not exist).

Attributes follow Langfuse's OTel mapping (langfuse.com/integrations/native/opentelemetry, read 2026-12-14):
  - langfuse.observation.type: span, retriever, embedding, generation, guardrail, evaluator
  - langfuse.observation.input / output: only when content capture is on, always redacted and truncated
  - gen_ai.request.model and gen_ai.usage.input_tokens / output_tokens on the generation
  - langfuse.prompt.name / version on the generation, linking it to the managed prompt version that produced it
  - langfuse.session.id, langfuse.user.id, langfuse.trace.name, langfuse.trace.tags, langfuse.release: copied onto
    every span by tracing.TraceAttributes (Langfuse v4 aggregates trace fields from observations)
"""
from __future__ import annotations

import hashlib
import json
import math
import re
from dataclasses import dataclass, field

from opentelemetry import trace
from opentelemetry.trace import Status, StatusCode

from .prompts import DEFAULT_PROMPT, ManagedPrompt
from .redaction import redact

TRACER_NAME = "traced_rag.langfuse_demo"
TYPE = "langfuse.observation.type"
MODEL = "extractive-demo-v1"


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
    capture_content: bool = False  # export question, passages, prompt and answer text (synthetic data only)
    max_chars: int = 1000
    top_k: int = 3
    rrf_k: int = 60


@dataclass
class Answer:
    text: str
    grounded: bool
    citations: list[str] = field(default_factory=list)
    gate_stage: str = ""
    citations_valid: bool = False
    trace_id: str = ""
    root_span_id: str = ""


def terms(text: str) -> list[str]:
    return [t for t in re.findall(r"[a-z0-9]+", text.lower()) if t not in STOP and len(t) > 2]


def embed(text: str, dims: int = 32) -> list[float]:
    """A deterministic hashed bag-of-words 'embedding' (no model): enough to give the vector path real work."""
    v = [0.0] * dims
    for t in terms(text):
        v[int(hashlib.sha256(t.encode()).hexdigest(), 16) % dims] += 1.0
    n = math.sqrt(sum(x * x for x in v)) or 1.0
    return [x / n for x in v]


def tokens(text: str) -> int:
    return len(re.findall(r"\S+", text))


class Pipeline:
    """route -> (lexical, embed, vector) -> fusion -> rerank -> context -> generate -> claim gate -> citations -> respond.
    `generator` is injectable so tests can simulate a model that writes a wrong claim."""

    def __init__(self, settings: Settings | None = None, generator=None, corpus: list[Doc] | None = None,
                 prompt: ManagedPrompt | None = None):
        self.s = settings or Settings()
        self.generate_fn = generator or self.extractive_generator
        self.corpus = corpus or CORPUS
        self.prompt = prompt or DEFAULT_PROMPT
        self.tracer = trace.get_tracer(TRACER_NAME)
        self._doc_vectors = {d.id: embed(d.title + " " + d.text) for d in self.corpus}

    # -- content: nothing leaves the process unless capture is on, and then only redacted and truncated --
    def _io(self, span, key: str, value) -> None:
        if not self.s.capture_content or value in (None, "", []):
            return
        text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
        span.set_attribute(f"langfuse.observation.{key}", redact(text)[: self.s.max_chars])

    def ask(self, question: str) -> Answer:
        with self.tracer.start_as_current_span("rag.query") as root:
            root.set_attribute(TYPE, "chain")
            self._io(root, "input", question)
            try:
                route = self.route(question)
                lexical = self.lexical(question)
                qvec = self.embed_query(question)
                dense = self.vector(qvec)
                fused = self.fuse(lexical, dense)
                ranked = self.rerank(fused)
                context = self.assemble(ranked)
                draft = self.generate(question, context)
                answer = self.claim_gate(draft, context)
                answer = self.validate_citations(answer, context)
                answer = self.respond(answer)
                root.set_attribute("langfuse.observation.metadata.route", route)
                root.set_attribute("langfuse.observation.metadata.grounded", answer.grounded)
                root.set_attribute("langfuse.observation.metadata.gate_stage", answer.gate_stage)
                self._io(root, "output", answer.text)
                root.set_status(Status(StatusCode.OK))
                answer.trace_id = format(root.get_span_context().trace_id, "032x")
                answer.root_span_id = format(root.get_span_context().span_id, "016x")
                return answer
            except Exception as e:  # recorded with a redacted message, then re-raised
                msg = redact(str(e))[:200]
                root.set_attribute("langfuse.observation.level", "ERROR")
                root.set_attribute("langfuse.observation.status_message", msg)
                root.set_status(Status(StatusCode.ERROR, msg))
                root.add_event("exception", {"exception.type": type(e).__name__, "exception.message": redact(str(e))[:500]})
                raise

    def route(self, question: str) -> str:
        with self.tracer.start_as_current_span("rag.route") as s:
            s.set_attribute(TYPE, "span")
            route = "direct" if re.search(r"\bv\d\b|specification", question, re.I) else "hybrid"
            s.set_attribute("langfuse.observation.metadata.strategy", route)
            return route

    def lexical(self, question: str) -> list[tuple[Doc, float]]:
        with self.tracer.start_as_current_span("rag.retrieve.lexical") as s:
            s.set_attribute(TYPE, "retriever")
            q = set(terms(question))
            scored = [(d, len(q & set(terms(d.title + " " + d.text))) / (len(q) or 1)) for d in self.corpus]
            hits = [(d, round(sc, 3)) for d, sc in sorted(scored, key=lambda x: -x[1]) if sc > 0]
            s.set_attribute("langfuse.observation.metadata.candidates", len(hits))
            self._io(s, "input", question)
            self._io(s, "output", [{"id": d.id, "score": sc} for d, sc in hits])
            return hits

    def embed_query(self, question: str) -> list[float]:
        with self.tracer.start_as_current_span("rag.embed") as s:
            s.set_attribute(TYPE, "embedding")
            s.set_attribute("gen_ai.request.model", "hashed-bow-32")
            v = embed(question)
            s.set_attribute("gen_ai.usage.input_tokens", tokens(question))
            s.set_attribute("langfuse.observation.metadata.dimensions", len(v))
            return v

    def vector(self, qvec: list[float]) -> list[tuple[Doc, float]]:
        with self.tracer.start_as_current_span("rag.retrieve.vector") as s:
            s.set_attribute(TYPE, "retriever")
            scored = [(d, round(sum(a * b for a, b in zip(qvec, self._doc_vectors[d.id])), 3)) for d in self.corpus]
            hits = [(d, sc) for d, sc in sorted(scored, key=lambda x: -x[1]) if sc > 0.1]
            s.set_attribute("langfuse.observation.metadata.candidates", len(hits))
            self._io(s, "output", [{"id": d.id, "score": sc} for d, sc in hits])
            return hits

    def fuse(self, lexical, dense) -> list[tuple[Doc, float]]:
        """Reciprocal rank fusion of the two candidate lists."""
        with self.tracer.start_as_current_span("rag.fusion") as s:
            s.set_attribute(TYPE, "span")
            score: dict[str, float] = {}
            docs = {}
            for lst in (lexical, dense):
                for rank, (d, _) in enumerate(lst):
                    docs[d.id] = d
                    score[d.id] = score.get(d.id, 0.0) + 1.0 / (self.s.rrf_k + rank + 1)
            fused = [(docs[i], round(sc, 5)) for i, sc in sorted(score.items(), key=lambda x: -x[1])]
            # Only documents with lexical evidence survive; the vector path alone cannot introduce an answer source.
            lex_ids = {d.id for d, _ in lexical}
            fused = [(d, sc) for d, sc in fused if d.id in lex_ids]
            s.set_attribute("langfuse.observation.metadata.lexical", len(lexical))
            s.set_attribute("langfuse.observation.metadata.vector", len(dense))
            s.set_attribute("langfuse.observation.metadata.fused", len(fused))
            return fused

    def rerank(self, fused) -> list[tuple[Doc, float]]:
        with self.tracer.start_as_current_span("rag.rerank") as s:
            s.set_attribute(TYPE, "span")
            # Superseded documents sink below current ones.
            ranked = sorted(fused, key=lambda h: (h[0].status == "superseded", -h[1]))[: self.s.top_k]
            s.set_attribute("langfuse.observation.metadata.top_k", self.s.top_k)
            s.set_attribute("langfuse.observation.metadata.dropped", max(0, len(fused) - len(ranked)))
            self._io(s, "output", [{"id": d.id, "status": d.status} for d, _ in ranked])
            return ranked

    def assemble(self, ranked) -> list[Doc]:
        with self.tracer.start_as_current_span("rag.context") as s:
            s.set_attribute(TYPE, "span")
            ctx = [d for d, _ in ranked]
            s.set_attribute("langfuse.observation.metadata.passages", len(ctx))
            s.set_attribute("langfuse.observation.metadata.chars", sum(len(d.text) for d in ctx))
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
            s.set_attribute(TYPE, "generation")
            s.set_attribute("gen_ai.request.model", MODEL)
            s.set_attribute("langfuse.observation.model.parameters", json.dumps({"temperature": 0}))
            s.set_attribute("langfuse.prompt.name", self.prompt.name)
            s.set_attribute("langfuse.prompt.version", self.prompt.version)
            passages = "\n".join(f"[{i + 1}] {d.title}: {d.text}" for i, d in enumerate(context))
            prompt_text = self.prompt.compile(question=question, passages=passages)
            self._io(s, "input", prompt_text)
            draft = self.generate_fn(question, context)
            s.set_attribute("gen_ai.usage.input_tokens", tokens(prompt_text))
            s.set_attribute("gen_ai.usage.output_tokens", tokens(draft))
            self._io(s, "output", draft)
            return draft

    def claim_gate(self, draft: str, context: list[Doc]) -> Answer:
        """Accept a draft only if every figure and every negation it states is backed by the cited passage."""
        with self.tracer.start_as_current_span("rag.claim_gate") as s:
            s.set_attribute(TYPE, "guardrail")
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
            s.set_attribute("langfuse.observation.metadata.accepted", ok)
            s.set_attribute("langfuse.observation.metadata.stage", stage)
            if not ok:
                s.set_attribute("langfuse.observation.level", "WARNING")
                s.set_attribute("langfuse.observation.status_message", f"claim rejected: {stage}")
            text = draft if ok else "The demo could not verify an answer from its sources."
            return Answer(text=text, grounded=ok, gate_stage=stage)

    def validate_citations(self, answer: Answer, context: list[Doc]) -> Answer:
        """Every [n] marker must point at a passage that was in the context, and superseded sources are not citable."""
        with self.tracer.start_as_current_span("rag.citations") as s:
            s.set_attribute(TYPE, "evaluator")
            refs = [int(x) for x in re.findall(r"\[(\d+)\]", answer.text)]
            valid = bool(refs) and all(1 <= r <= len(context) and context[r - 1].status != "superseded" for r in refs)
            answer.citations = [context[r - 1].id for r in refs if 1 <= r <= len(context)] if valid else []
            answer.citations_valid = valid or not answer.grounded
            s.set_attribute("langfuse.observation.metadata.markers", len(refs))
            s.set_attribute("langfuse.observation.metadata.valid", valid)
            return answer

    def respond(self, answer: Answer) -> Answer:
        with self.tracer.start_as_current_span("rag.response") as s:
            s.set_attribute(TYPE, "span")
            s.set_attribute("langfuse.observation.metadata.citations", len(answer.citations))
            s.set_attribute("langfuse.observation.metadata.grounded", answer.grounded)
            self._io(s, "output", answer.text)
            return answer
