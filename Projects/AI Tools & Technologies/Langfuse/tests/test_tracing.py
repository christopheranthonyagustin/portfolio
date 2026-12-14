"""Offline tests: an in-memory exporter and a local fake collector stand in for Langfuse (no server, no network)."""
from __future__ import annotations

import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

import pytest
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

from run_demo import wrong_figures
from traced_rag import tracing
from traced_rag.pipeline import CORPUS, Doc, Pipeline, Settings
from traced_rag.prompts import ManagedPrompt
from traced_rag.redaction import MARKER, redact

Q = "Can contractors access the Orion VPN from personal devices?"
NAMES = ["rag.route", "rag.retrieve.lexical", "rag.embed", "rag.retrieve.vector", "rag.fusion", "rag.rerank", "rag.context",
         "rag.generate", "rag.claim_gate", "rag.citations", "rag.response"]


@pytest.fixture()
def spans():
    exporter = InMemorySpanExporter()
    provider = TracerProvider(resource=Resource.create({"service.name": "test"}))
    provider.add_span_processor(tracing.TraceAttributeProcessor())
    provider.add_span_processor(SimpleSpanProcessor(exporter))

    def run(question=Q, **kw):
        exporter.clear()
        p = Pipeline(**kw)
        p.tracer = provider.get_tracer("test")
        answer = p.ask(question)
        finished = exporter.get_finished_spans()
        return answer, {s.name: s for s in finished}, finished
    yield run
    provider.shutdown()


def test_tracing_is_off_by_default():
    assert tracing.start() is None
    assert Settings().capture_content is False


@pytest.mark.parametrize("host", ["http://example.com", "https://cloud.langfuse.com", "http://10.1.2.3:3000", "ftp://127.0.0.1",
                                  "http://user:pw@127.0.0.1:3000", "not a url"])
def test_only_loopback_hosts_are_allowed(host):
    with pytest.raises(ValueError):
        tracing.start(True, host, "pk-lf-x", "sk-lf-x")


@pytest.mark.parametrize("host", ["http://127.0.0.1:3000", "http://localhost:3000", "http://[::1]:3000"])
def test_loopback_hosts_are_accepted(host):
    assert tracing.is_loopback(host + tracing.OTEL_PATH)


def test_keys_are_required_for_the_real_exporter():
    with pytest.raises(ValueError):
        tracing.start(True, "http://127.0.0.1:3000", "", "")


def test_auth_headers_are_basic_and_ask_for_v4_ingestion():
    h = tracing.auth_headers("pk-lf-1", "sk-lf-2")
    assert h["Authorization"] == "Basic cGstbGYtMTpzay1sZi0y"
    assert h["x-langfuse-ingestion-version"] == "4"


def test_one_trace_with_the_full_hierarchy(spans):
    answer, by_name, all_spans = spans()
    assert answer.grounded and answer.citations == ["policy"]
    root = by_name["rag.query"]
    assert root.parent is None
    assert len(all_spans) == 12
    assert {s.context.trace_id for s in all_spans} == {root.context.trace_id}
    for name in NAMES:
        assert by_name[name].parent.span_id == root.context.span_id, name
        assert root.start_time <= by_name[name].start_time <= by_name[name].end_time <= root.end_time
    assert answer.trace_id == format(root.context.trace_id, "032x")


def test_observation_types_follow_the_langfuse_mapping(spans):
    _, by_name, _ = spans()
    types = {n: s.attributes["langfuse.observation.type"] for n, s in by_name.items()}
    assert types == {"rag.query": "chain", "rag.route": "span", "rag.retrieve.lexical": "retriever", "rag.embed": "embedding",
                     "rag.retrieve.vector": "retriever", "rag.fusion": "span", "rag.rerank": "span", "rag.context": "span",
                     "rag.generate": "generation", "rag.claim_gate": "guardrail", "rag.citations": "evaluator",
                     "rag.response": "span"}


def test_generation_carries_model_usage_and_prompt_link(spans):
    _, by_name, _ = spans(prompt=ManagedPrompt("orion-answer", 3, "Q: {{question}}\n{{passages}}", ("production",), "langfuse"))
    g = by_name["rag.generate"].attributes
    assert g["gen_ai.request.model"] == "extractive-demo-v1"
    assert g["gen_ai.usage.input_tokens"] > 0 and g["gen_ai.usage.output_tokens"] > 0
    assert g["langfuse.prompt.name"] == "orion-answer" and g["langfuse.prompt.version"] == 3


def test_trace_attributes_are_copied_onto_every_span(spans):
    with tracing.TraceAttributes(session_id="s-1", user_id="u-1", tags=["orion", "test"], trace_name="orion-question"):
        _, _, all_spans = spans()
    for s in all_spans:
        assert s.attributes["langfuse.session.id"] == "s-1"
        assert s.attributes["langfuse.user.id"] == "u-1"
        assert tuple(s.attributes["langfuse.trace.tags"]) == ("orion", "test")
        assert s.attributes["langfuse.trace.name"] == "orion-question"


def test_trace_attributes_do_not_leak_after_the_block(spans):
    with tracing.TraceAttributes(session_id="s-1"):
        pass
    _, _, all_spans = spans()
    assert all("langfuse.session.id" not in s.attributes for s in all_spans)


def test_content_is_not_exported_by_default(spans):
    _, _, all_spans = spans()
    for s in all_spans:
        assert not any(k.startswith("langfuse.observation.input") or k.startswith("langfuse.observation.output") for k in s.attributes)


def test_content_capture_exports_redacted_truncated_text(spans):
    q = "Can contractors use the VPN? my password=hunter2 mail me at a.person@example.com " + "x" * 3000
    _, by_name, _ = spans(question=q, settings=Settings(capture_content=True, max_chars=200))
    root_in = by_name["rag.query"].attributes["langfuse.observation.input"]
    assert "hunter2" not in root_in and "a.person@example.com" not in root_in and MARKER in root_in
    assert len(root_in) <= 200
    assert "langfuse.observation.input" in by_name["rag.generate"].attributes  # the compiled prompt


def test_wrong_figures_are_rejected_and_flagged(spans):
    answer, by_name, _ = spans(question="What is the approved Orion budget?", generator=wrong_figures)
    assert not answer.grounded and answer.gate_stage == "figure-mismatch"
    gate = by_name["rag.claim_gate"].attributes
    assert gate["langfuse.observation.level"] == "WARNING"
    assert gate["langfuse.observation.metadata.accepted"] is False


def test_superseded_sources_are_ranked_below_current_ones(spans):
    answer, by_name, _ = spans(question="What is the Orion public API rate limit in specification v2?")
    assert answer.grounded and "500" in answer.text and answer.citations == ["api-v2"]


def test_citation_to_a_superseded_source_is_invalid(spans):
    corpus = [Doc("old", "Old rate limit", "The rate limit is 100 per minute.", status="superseded")]
    answer, by_name, _ = spans(question="What is the rate limit?", corpus=corpus)
    assert by_name["rag.citations"].attributes["langfuse.observation.metadata.valid"] is False
    assert answer.citations == []


def test_errors_are_recorded_with_a_redacted_message(spans):
    def boom(q, c):
        raise RuntimeError("model failed with api_key=sk-abcdefghijklmnopqrstuvwxyz")
    with pytest.raises(RuntimeError):
        spans(generator=boom)


def test_error_span_attributes(spans):
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))

    def boom(q, c):
        raise RuntimeError("model failed with api_key=sk-abcdefghijklmnopqrstuvwxyz")
    p = Pipeline(generator=boom)
    p.tracer = provider.get_tracer("t")
    with pytest.raises(RuntimeError):
        p.ask(Q)
    root = next(s for s in exporter.get_finished_spans() if s.name == "rag.query")
    assert root.attributes["langfuse.observation.level"] == "ERROR"
    assert "sk-abc" not in root.attributes["langfuse.observation.status_message"]


def test_redaction_rules():
    assert redact("Authorization: Basic cGstbGYtMTpzay1sZi0y") == "Authorization: " + MARKER
    assert MARKER in redact("key sk-lf-0123456789abcdef")
    assert redact("") == ""


def test_the_untraced_pipeline_answers_the_same(spans):
    traced, _, _ = spans()
    plain = Pipeline().ask(Q)
    assert (plain.text, plain.grounded, plain.citations) == (traced.text, traced.grounded, traced.citations)


class _Collector(BaseHTTPRequestHandler):
    received: list = []

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        _Collector.received.append((self.path, {k.lower(): v for k, v in self.headers.items()}, len(body)))
        self.send_response(200)
        self.end_headers()

    def log_message(self, *a):
        pass


def test_exports_otlp_protobuf_to_the_langfuse_path_with_auth():
    srv = HTTPServer(("127.0.0.1", 0), _Collector)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    _Collector.received.clear()
    try:
        provider = tracing.start(True, f"http://127.0.0.1:{srv.server_port}", "pk-lf-test", "sk-lf-test")
        p = Pipeline()
        p.tracer = provider.get_tracer("t")
        p.ask(Q)
        tracing.stop(provider)
    finally:
        srv.shutdown()
    assert _Collector.received, "nothing exported"
    path, headers, size = _Collector.received[0]
    assert path == "/api/public/otel/v1/traces"
    assert headers["content-type"] == "application/x-protobuf"
    assert headers["authorization"].startswith("Basic ") and headers["x-langfuse-ingestion-version"] == "4"
    assert size > 0


def test_a_collector_that_is_down_never_blocks_a_query():
    # Port 9 (discard) has no listener on a normal machine: the export fails in the background.
    provider = tracing.start(True, "http://127.0.0.1:9", "pk-lf-test", "sk-lf-test", timeout_s=0.5)
    p = Pipeline()
    p.tracer = provider.get_tracer("t")
    t0 = time.perf_counter()
    answers = [p.ask(Q) for _ in range(20)]
    elapsed = time.perf_counter() - t0
    t1 = time.perf_counter()
    tracing.stop(provider, timeout_ms=2000)
    assert all(a.grounded for a in answers)
    assert elapsed < 1.0, f"queries took {elapsed:.2f}s with the collector down"
    assert time.perf_counter() - t1 < 10.0


def test_experiment_item_marks_only_the_root_and_points_at_itself(spans):
    with tracing.ExperimentItem("exp-1", "extractive-run", "ds-1", "orion-demo-01", {"required_facts": ["x"]}, "demo"):
        answer, by_name, all_spans = spans()
    root = by_name["rag.query"]
    assert root.attributes["langfuse.experiment.item.id"] == "orion-demo-01"
    assert root.attributes["langfuse.experiment.item.root_observation_id"] == format(root.context.span_id, "016x") == answer.root_span_id
    assert root.attributes["langfuse.experiment.item.expected_output"] == '{"required_facts": ["x"]}'
    for s in all_spans:
        assert s.attributes["langfuse.experiment.id"] == "exp-1"
        assert s.attributes["langfuse.experiment.dataset.id"] == "ds-1"
        if s is not root:
            assert "langfuse.experiment.item.id" not in s.attributes