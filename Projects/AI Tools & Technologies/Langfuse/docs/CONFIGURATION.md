# Configuration

## Demo (Python)
| Setting | Where | Default | Notes |
|---|---|---|---|
| Tracing on | `run_demo.py --trace`, `tracing.start(enabled=True, ...)` | off | `start()` returns `None` when off: no provider, no export |
| Langfuse host | `--host`, `LANGFUSE_HOST` | `http://127.0.0.1:3000` | must be loopback; anything else raises `ValueError` |
| Keys | `LANGFUSE_PUBLIC_KEY`, `LANGFUSE_SECRET_KEY` | none | set by `scripts\langfuse-env.ps1` from `demo\config\.env` |
| Content capture | `--capture-content`, `Settings.capture_content` | off | question, prompt, candidates and answer, redacted and truncated |
| Max content | `Settings.max_chars` | 1000 | per attribute |
| Managed prompt | `--managed-prompt` | bundled fallback (v0) | fetches `orion-answer` label `production`; falls back on any error |
| Export | `BatchSpanProcessor`, 1 s schedule, 2 s export timeout | | export never blocks a query |

## Langfuse server (`demo/config/docker-compose.yml` + `.env`)
| Variable | Value here | Why |
|---|---|---|
| `TELEMETRY_ENABLED` | `false` | no usage telemetry to Langfuse |
| `AUTH_DISABLE_SIGNUP` | `true` | only the headless-init user exists |
| `LANGFUSE_INIT_ORG_ID/NAME`, `LANGFUSE_INIT_PROJECT_ID/NAME`, `LANGFUSE_INIT_PROJECT_PUBLIC_KEY/SECRET_KEY`, `LANGFUSE_INIT_USER_*` | from `.env` | headless setup, no clicking through a UI |
| `POSTGRES_PASSWORD`, `CLICKHOUSE_PASSWORD`, `REDIS_AUTH`, `MINIO_ROOT_PASSWORD`, `SALT`, `ENCRYPTION_KEY`, `NEXTAUTH_SECRET` | random | generated once by `langfuse-env.ps1` |
| `LANGFUSE_PORT`, `LANGFUSE_MINIO_PORT` | 3000, 9090 | host ports, bound to 127.0.0.1 |
| `LANGFUSE_S3_BATCH_EXPORT_ENABLED` | `false` | not needed |
| `restart` | `"no"` | never starts at boot |

## OpenTelemetry for any language
```
OTEL_EXPORTER_OTLP_TRACES_ENDPOINT=http://127.0.0.1:3000/api/public/otel/v1/traces
OTEL_EXPORTER_OTLP_TRACES_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic%20<base64(pk:sk)>,x-langfuse-ingestion-version=4
```
For .NET, `AddOtlpExporter(o => { o.Endpoint = new Uri(".../api/public/otel/v1/traces"); o.Protocol = OtlpExportProtocol.HttpProtobuf; })`
plus the headers variable is enough (verified with Mindora, OpenTelemetry .NET 1.21.0).

## Attributes worth setting (Langfuse mapping)
- On every span: `langfuse.session.id`, `langfuse.user.id`, `langfuse.trace.name`, `langfuse.trace.tags`, `langfuse.release`, `langfuse.environment`.
- Type: `langfuse.observation.type` (span, generation, embedding, retriever, guardrail, evaluator, chain, tool, agent, event).
- Generation: `gen_ai.request.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `langfuse.prompt.name`, `langfuse.prompt.version`.
- I/O (only with consent): `langfuse.observation.input`, `langfuse.observation.output` (JSON strings for structures).
- Status: `langfuse.observation.level` (DEBUG, DEFAULT, WARNING, ERROR), `langfuse.observation.status_message`.
- Experiment items: see `docs/ARCHITECTURE.md` and `traced_rag/tracing.py` (`ExperimentItem`).
