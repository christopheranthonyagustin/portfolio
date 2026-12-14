"""Opt-in tracing to a local Langfuse: OTLP/HTTP (protobuf) with a batch processor, or nothing at all.

Langfuse accepts OTLP over HTTP only (no gRPC) at /api/public/otel/v1/traces, authenticated with HTTP Basic
(public key : secret key). `x-langfuse-ingestion-version: 4` asks for real-time ingestion in Langfuse v4.
"""
from __future__ import annotations

import base64
import contextvars
import ipaddress
from urllib.parse import urlparse

from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import SpanProcessor, TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor

DEFAULT_HOST = "http://127.0.0.1:3000"
OTEL_PATH = "/api/public/otel/v1/traces"

# Trace-wide attributes (session, user, tags, release, trace name). Langfuse v4 builds trace fields from observations,
# so they are copied onto every span started while they are set.
_trace_attrs: contextvars.ContextVar[dict] = contextvars.ContextVar("langfuse_trace_attrs", default={})


class TraceAttributes:
    """with TraceAttributes(session_id="s1", user_id="demo", tags=["orion"]): pipeline.ask(...)"""

    def __init__(self, session_id: str | None = None, user_id: str | None = None, tags: list[str] | None = None,
                 trace_name: str | None = None, release: str | None = None, environment: str | None = None):
        a = {}
        if session_id: a["langfuse.session.id"] = session_id
        if user_id: a["langfuse.user.id"] = user_id
        if tags: a["langfuse.trace.tags"] = list(tags)
        if trace_name: a["langfuse.trace.name"] = trace_name
        if release: a["langfuse.release"] = release
        if environment: a["langfuse.environment"] = environment
        self.attrs, self._token = a, None

    def __enter__(self):
        self._token = _trace_attrs.set({**_trace_attrs.get(), **self.attrs})
        return self

    def __exit__(self, *exc):
        _trace_attrs.reset(self._token)


_item_attrs: contextvars.ContextVar[dict] = contextvars.ContextVar("langfuse_experiment_item", default={})


class ExperimentItem:
    """Marks the next trace as one item of a Langfuse v4 experiment (dataset run).

    Langfuse v4 has no REST call that creates experiment runs (POST /api/public/dataset-run-items is a deprecated
    compatibility path). Runs are built from OTel attributes: experiment context on every span, item identity on the
    item's root span, whose langfuse.experiment.item.root_observation_id must equal its own span id.
    (langfuse.com/docs/evaluation/experiments/experiments-via-opentelemetry, read 2026-12-14)
    """

    def __init__(self, experiment_id: str, experiment_name: str, dataset_id: str, item_id: str,
                 expected_output=None, description: str | None = None):
        import json as _json
        self.context = TraceAttributes()
        self.context.attrs = {"langfuse.experiment.id": experiment_id, "langfuse.experiment.name": experiment_name,
                              "langfuse.experiment.dataset.id": dataset_id}
        self.item = {"langfuse.experiment.item.id": item_id}
        if expected_output is not None:
            self.item["langfuse.experiment.item.expected_output"] = _json.dumps(expected_output)
        if description:
            self.item["langfuse.experiment.description"] = description
        self._token = None

    def __enter__(self):
        self.context.__enter__()
        self._token = _item_attrs.set(self.item)
        return self

    def __exit__(self, *exc):
        _item_attrs.reset(self._token)
        self.context.__exit__(*exc)


class TraceAttributeProcessor(SpanProcessor):
    def on_start(self, span, parent_context=None):
        for k, v in _trace_attrs.get().items():
            span.set_attribute(k, v)
        item = _item_attrs.get()
        if item and span.parent is None:  # the item's root span: identity plus a pointer to itself
            for k, v in item.items():
                span.set_attribute(k, v)
            span.set_attribute("langfuse.experiment.item.root_observation_id", format(span.context.span_id, "016x"))


def is_loopback(endpoint: str) -> bool:
    try:
        u = urlparse(endpoint)
    except ValueError:
        return False
    if u.scheme not in ("http", "https") or u.username or u.password or not u.hostname:
        return False
    if u.hostname == "localhost":
        return True
    try:
        return ipaddress.ip_address(u.hostname).is_loopback
    except ValueError:
        return False


def auth_headers(public_key: str, secret_key: str) -> dict[str, str]:
    token = base64.b64encode(f"{public_key}:{secret_key}".encode()).decode()
    return {"Authorization": f"Basic {token}", "x-langfuse-ingestion-version": "4"}


def start(enabled: bool = False, host: str = DEFAULT_HOST, public_key: str = "", secret_key: str = "",
          service: str = "traced-rag-langfuse-demo", timeout_s: float = 2.0, exporter=None) -> TracerProvider | None:
    """Returns a provider exporting in the background, or None when tracing is off.
    Refuses a non-loopback host: this project never sends traces off the machine."""
    if not enabled:
        return None
    endpoint = host.rstrip("/") + OTEL_PATH
    if not is_loopback(endpoint):
        raise ValueError("Langfuse host must be http(s) on 127.0.0.1, ::1 or localhost")
    if exporter is None:
        if not (public_key and secret_key):
            raise ValueError("public and secret key are required (scripts/langfuse-env.ps1 sets them)")
        exporter = OTLPSpanExporter(endpoint=endpoint, headers=auth_headers(public_key, secret_key), timeout=timeout_s)
    provider = TracerProvider(resource=Resource.create({"service.name": service}))
    provider.add_span_processor(TraceAttributeProcessor())
    provider.add_span_processor(BatchSpanProcessor(exporter, schedule_delay_millis=1000))
    return provider


def stop(provider: TracerProvider | None, timeout_ms: int = 3000) -> None:
    if provider is not None:
        provider.force_flush(timeout_ms)
        provider.shutdown()
