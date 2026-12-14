# Configuration

## Phoenix server (`scripts/phoenix-env.ps1`)
Dot-sourced by `start.ps1` and `stop.ps1`. Each variable was verified in the installed arize-phoenix 23.0.0 `phoenix/config.py`.

| Variable | Value | Why |
|---|---|---|
| `PHOENIX_WORKING_DIR` | `<project>\data` | isolated SQLite store for this project only |
| `PHOENIX_HOST` | `127.0.0.1` | loopback only (also the default) |
| `PHOENIX_PORT` | `6006` | UI, REST API and OTLP/HTTP (`/v1/traces`) |
| `PHOENIX_GRPC_PORT` | `4317` | OTLP/gRPC |
| `PHOENIX_TELEMETRY_ENABLED` | `false` | product-analytics pixels off |
| `PHOENIX_ALLOW_EXTERNAL_RESOURCES` | `false` | no public-internet requests of its own |
| `PHOENIX_DISABLE_MODEL_COST_AUTO_UPDATE` | `true` | no price downloads |
| `PHOENIX_DEFAULT_RETENTION_POLICY_DAYS` | `30` | traces purged after 30 days (0 keeps them forever) |

Authentication (`PHOENIX_ENABLE_AUTH`) is off, which is why the server must stay on loopback.

## Demo (`demo/src/run_demo.py`)
| Option | Default | Effect |
|---|---|---|
| `--trace` | off | export spans; without it no tracer provider is created |
| `--endpoint` | `http://127.0.0.1:6006/v1/traces` | OTLP/HTTP endpoint; must be loopback without credentials |
| `--project` | `traced-rag-demo` | Phoenix project (resource attribute `openinference.project.name`) |
| `--capture-content` | off | also export question, passages and answers, redacted and truncated |

Pipeline settings (`traced_rag.pipeline.Settings`): `capture_content` (default False), `max_chars` for exported text, `top_k` for the reranker. The exporter uses a batch processor with a 2 s timeout and a 3 s bounded shutdown (`traced_rag/tracing.py`).

## Inspector (`demo/src/inspect_traces.py`)
`--base-url` (loopback only, default `http://127.0.0.1:6006`), `--project`, `--expect-traces`, `--expect-spans-per-trace`, `--expect-content`. Exit code 1 means a check failed.

## Mindora (optional integration)
The equivalent switches in Mindora's `config.json` under `Mindora:Observability` are listed in [../demo/examples/mindora-integration/config.example.json](../demo/examples/mindora-integration/config.example.json):

| Key | Default |
|---|---|
| `Enabled` | `false` |
| `OtlpEndpoint` | `http://127.0.0.1:6006/v1/traces` (must be loopback) |
| `ProjectName` | `mindora` |
| `CaptureContent` | `false` (only for synthetic data) |
| `MaxContentChars` | `1000` |
| `ExportTimeoutMs` | `2000` |

Environment-variable form: `MINDORA__Observability__Enabled=true`.
