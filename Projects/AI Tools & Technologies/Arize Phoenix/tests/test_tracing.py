"""Offline tests: an in-memory exporter stands in for Phoenix, so no server or network is needed."""
from __future__ import annotations

import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

import pytest
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter
from opentelemetry.trace import StatusCode

from traced_rag import tracing
from traced_rag.evaluation import answers_question
from traced_rag.pipeline import Pipeline, Settings
from traced_rag.redaction import MARKER, redact

Q = "Can contractors access the Orion VPN from personal devices?"


@pytest.fixture()
def spans():
    exporter = InMemorySpanExporter()
    provider = TracerProvider(resource=Resource.create({"openinference.project.name": "test"}))
    provider.add_span_processor(SimpleSpanProcessor(exporter))

    def run(pipeline_kwargs=None, question=Q):
        p = Pipeline(**(pipeline_kwargs or {}))
        p.tracer = provider.get_tracer("test")
        answer = p.ask(question)
        return answer, {s.name: s for s in exporter.get_finished_spans()}, exporter.get_finished_spans()
    yield run
    provider.shutdown()


def test_tracing_is_off_by_default():
    assert tracing.start() is None
    assert Settings().capture_content is False


@pytest.mark.parametrize("endpoint", ["http://example.com/v1/traces", "http://10.1.2.3:6006/v1/traces", "ftp://127.0.0.1/x",
                                      "http://user:pw@127.0.0.1:6006/v1/traces", "not a url"])
def test_only_loopback_endpoints_are_allowed(endpoint):
    with pytest.raises(ValueError):
        tracing.start(True, endpoint)


@pytest.mark.parametrize("endpoint", ["http://127.0.0.1:6006/v1/traces", "http://localhost:6006/v1/traces", "http://[::1]:6006/v1/traces"])
def test_loopback_endpoints_are_accepted(endpoint):
    assert tracing.is_loopback(endpoint)


def test_one_trace_with_the_full_hierarchy(spans):
    answer, by_name, all_spans = spans()
    assert answer.grounded
    root = by_name["rag.query"]
    for name in ["rag.route", "rag.retrieve", "rag.rerank", "rag.context", "rag.generate", "rag.claim_gate", "rag.response"]:
        assert by_name[name].parent.span_id == root.context.span_id
        assert by_name[name].context.trace_id == root.context.trace_id
    assert root.status.status_code == StatusCode.OK
    assert len({s.context.trace_id for s in all_spans}) == 1


def test_openinference_attributes(spans):
    _, by_name, _ = spans()
    assert by_name["rag.retrieve"].attributes["openinference.span.kind"] == "RETRIEVER"
    assert by_name["rag.retrieve"].attributes["retrieval.documents.0.document.id"] == "policy"
    assert by_name["rag.rerank"].attributes["openinference.span.kind"] == "RERANKER"
    llm = by_name["rag.generate"].attributes
    assert llm["openinference.span.kind"] == "LLM" and llm["llm.token_count.total"] > 0
    assert by_name["rag.claim_gate"].attributes["rag.gate.accepted"] is True


def test_superseded_document_ranks_below_the_current_one(spans):
    _, by_name, _ = spans(question="What is the Orion public API rate limit in specification v2?")
    assert by_name["rag.rerank"].attributes["reranker.output_documents.0.document.id"] == "api-v2"


def test_a_wrong_figure_is_rejected_and_visible(spans):
    def wrong(question, context):
        return Pipeline.extractive_generator(question, context).replace("250,000", "2.5 million")
    answer, by_name, _ = spans({"generator": wrong}, "What is the approved Orion budget?")
    assert not answer.grounded
    assert by_name["rag.claim_gate"].attributes["rag.gate.stage"] == "figure-mismatch"
    assert by_name["rag.query"].attributes["rag.answer.grounded"] is False


def test_no_content_is_exported_by_default(spans):
    _, _, all_spans = spans()
    for s in all_spans:
        for k, v in s.attributes.items():
            assert k not in ("input.value", "output.value") and not k.endswith("document.content")
            assert "personal devices" not in str(v)


def test_captured_content_is_redacted_and_truncated(spans):
    q = Q + " my key is sk-abcdefghijklmnopqrstuvwx and mail me at someone@example.org"
    _, by_name, all_spans = spans({"settings": Settings(capture_content=True, max_chars=120)}, q)
    text = by_name["rag.query"].attributes["input.value"]
    assert "Can contractors" in text and MARKER in text
    assert "sk-abcdefghijklmnopqrstuvwx" not in text and "someone@example.org" not in text
    assert all(len(v) <= 120 for s in all_spans for k, v in s.attributes.items() if k in ("input.value", "output.value") or k.endswith("document.content"))


@pytest.mark.parametrize("secret", ["Authorization: Bearer abcdefgh12345678", "password=hunter2hunter2", "ghp_abcdefghijklmnopqrstuvwxyz0123",
                                    "api_key: 0123456789abcdef"])
def test_redaction(secret):
    assert MARKER in redact("value " + secret)


def test_errors_are_recorded_with_a_redacted_message(spans):
    def broken(question, context):
        raise RuntimeError("model failed for token=abc123secretvalue")
    with pytest.raises(RuntimeError):
        spans({"generator": broken})


def test_error_span_status(spans):
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    p = Pipeline(generator=lambda q, c: (_ for _ in ()).throw(RuntimeError("failed with password=hunter2hunter2")))
    p.tracer = provider.get_tracer("t")
    with pytest.raises(RuntimeError):
        p.ask(Q)
    root = next(s for s in exporter.get_finished_spans() if s.name == "rag.query")
    assert root.status.status_code == StatusCode.ERROR
    msg = root.events[0].attributes["exception.message"]
    assert "hunter2hunter2" not in msg and MARKER in msg


def test_tracing_does_not_change_answers(spans):
    plain = Pipeline().ask(Q)
    traced, _, _ = spans()
    assert (plain.text, plain.grounded, plain.citations) == (traced.text, traced.grounded, traced.citations)


def test_unreachable_collector_does_not_block():
    provider = tracing.start(True, "http://127.0.0.1:9/v1/traces", timeout_s=0.5)
    p = Pipeline()
    p.tracer = provider.get_tracer("t")
    t0 = time.monotonic()
    for _ in range(5):
        p.ask(Q)
    assert time.monotonic() - t0 < 2.0
    t0 = time.monotonic()
    tracing.stop(provider, 1000)
    assert time.monotonic() - t0 < 15.0


def test_export_sends_otlp_protobuf_to_a_local_collector():
    received = []

    class Collector(BaseHTTPRequestHandler):
        def do_POST(self):
            body = self.rfile.read(int(self.headers["Content-Length"]))
            received.append((self.path, self.headers["Content-Type"], body))
            self.send_response(200)
            self.end_headers()

        def log_message(self, *args):
            pass

    server = HTTPServer(("127.0.0.1", 0), Collector)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        provider = tracing.start(True, f"http://127.0.0.1:{server.server_port}/v1/traces", project="demo-test")
        p = Pipeline()
        p.tracer = provider.get_tracer("t")
        p.ask(Q)
        tracing.stop(provider)
    finally:
        server.shutdown()
    assert received and all(path == "/v1/traces" and ctype == "application/x-protobuf" for path, ctype, _ in received)
    body = b"".join(b for _, _, b in received)
    assert b"rag.claim_gate" in body and b"demo-test" in body and b"personal devices" not in body


def test_evaluator_flags_a_supported_but_off_question_answer():
    q = "Who is the Orion security officer?"
    answer = Pipeline().ask(q)
    assert answer.grounded  # every word is supported by the policy...
    assert answers_question(q, answer.text)["label"] == "fail"  # ...but it does not answer the question
    assert answers_question(Q, Pipeline().ask(Q).text)["label"] == "pass"
