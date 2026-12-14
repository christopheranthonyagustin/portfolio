# Optional integration example: Mindora (.NET) -> Langfuse

**Not standalone.** These two scripts are copies from `Projects/Mindora/observability/langfuse/scripts` and need the
Mindora repository (a Mindora build with its optional OpenTelemetry export, the Orion snapshot and dataset). They are
here to show how an existing .NET OpenTelemetry integration was connected to Langfuse without code changes. The
standalone demo of this project is `demo/src`.

## The whole integration
Mindora already exported OTLP/HTTP protobuf to Arize Phoenix behind an off-by-default, loopback-only option. For
Langfuse only the endpoint and one standard OpenTelemetry variable change, for the traced process only:
```
MINDORA__Observability__Enabled=true
MINDORA__Observability__OtlpEndpoint=http://127.0.0.1:3000/api/public/otel/v1/traces
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic%20<base64(public_key:secret_key)>,x-langfuse-ingestion-version=4
```
The OpenTelemetry .NET SDK (1.21.0) reads `OTEL_EXPORTER_OTLP_HEADERS` even when the endpoint is set in code.

## Scripts
- `trace-orion.js <mindora.exe> [repeats] [on|off|meta|down] [label]`: runs the 9 synthetic Orion cases on a
  hash-verified temp copy of the snapshot, with tracing on, off, metadata-only, or pointed at a dead port.
- `analyze.js check|evaluate|prompt|model|compare`: reads the observations back (v2 API) and checks completeness,
  hierarchy, timing, usage, cost and privacy; replays a run as a Langfuse v4 experiment (OTLP/JSON) with scores;
  exercises prompt versioning; registers a model price; compares wall-clock time.

Results: `reports/LANGFUSE_MINDORA_ASSESSMENT.md`.
