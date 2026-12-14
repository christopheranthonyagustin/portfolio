"""Opt-in tracing setup: OTLP/HTTP to a loopback collector (Phoenix) with a batch processor, or nothing at all."""
from __future__ import annotations

import ipaddress
from urllib.parse import urlparse

from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor

DEFAULT_ENDPOINT = "http://127.0.0.1:6006/v1/traces"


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


def start(enabled: bool = False, endpoint: str = DEFAULT_ENDPOINT, project: str = "traced-rag-demo",
          timeout_s: float = 2.0) -> TracerProvider | None:
    """Returns a provider exporting in the background, or None when tracing is off or the endpoint is not local."""
    if not enabled:
        return None
    if not is_loopback(endpoint):
        raise ValueError("tracing endpoint must be http(s) on 127.0.0.1, ::1 or localhost")
    provider = TracerProvider(resource=Resource.create({"service.name": "traced-rag-demo", "openinference.project.name": project}))
    provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter(endpoint=endpoint, timeout=timeout_s), schedule_delay_millis=1000))
    return provider


def stop(provider: TracerProvider | None, timeout_ms: int = 3000) -> None:
    if provider is not None:
        provider.force_flush(timeout_ms)
        provider.shutdown()
