---
name: langfuse-observability
description: Use when tracing an LLM or RAG application into a self-hosted Langfuse (v4) with OpenTelemetry: setting up or starting/stopping the local Docker stack, wiring an OTLP/HTTP exporter (Python, .NET or any language) with the right auth and attributes, using Langfuse prompt management, datasets, experiments, scores and model prices over REST, reading observations back through the v4 APIs, testing trace completeness and privacy, or running this project's demo and tests. Not for Arize Phoenix (use phoenix-observability), not for Langfuse Cloud or any external API, and never with production data.
license: MIT (this skill). Langfuse core is MIT; its ee/ folders are under a separate commercial licence and are not used.
---

# Langfuse observability (self-hosted, local, OpenTelemetry)

This skill belongs to the portfolio project `RAG observability with Langfuse`. It is self-contained: it needs only
this folder, Python 3.12 and Docker Desktop. Findings: `docs/LANGFUSE_RESEARCH_ASSESSMENT.md`; comparison with Phoenix:
`docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`; a .NET integration: `reports/LANGFUSE_MINDORA_ASSESSMENT.md`.

## Pinned versions (verified 2026-12-14)
- Langfuse `docker.langfuse.com/langfuse/langfuse:4.97.0` + `langfuse-worker:4.97.0` (GitHub v4.98.0 had no image yet).
- Postgres 17, ClickHouse 26.3.62.3, Redis 7, MinIO (Chainguard, by digest). About 4.3 GB of images, 2.2 GB RAM.
- Python: `opentelemetry-api/sdk/exporter-otlp-proto-http==1.46.1`, `pytest==9.2.0`. No Langfuse SDK.

## Architecture
web (UI, REST, `/api/public/otel`) -> Redis queue -> worker -> ClickHouse (observations, scores); Postgres (org,
project, keys, prompts, datasets); MinIO (raw events, media). Ingestion is asynchronous: poll after exporting.
Only 127.0.0.1:3000 and 127.0.0.1:9090 are published.

## Rules
1. Tracing is opt-in (`tracing.start(enabled=True, ...)`); without it nothing is exported.
2. Loopback only: exporter and REST client refuse any other host. No Langfuse Cloud, no paid API, no LLM connection.
3. No content by default; with `--capture-content` everything is redacted and truncated first. Synthetic data only.
4. Secrets are generated into git-ignored `demo/config/.env`; never commit or print them.
5. Use `scripts/start.ps1` / `stop.ps1`, not a bare `docker compose up` (the scripts load `.env` and wait for health).
6. Feasibility first: Docker running, >= 4 cores, ~2.5 GB free RAM, ~5 GB free disk.

## Setup and run
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 -PullImages
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1          # offline, 39 tests
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 -Live    # start, trace, inspect, experiment, stop
. .\scripts\langfuse-env.ps1                                                   # LANGFUSE_HOST / PUBLIC_KEY / SECRET_KEY
```

## Wiring any OpenTelemetry exporter
```
endpoint: http://127.0.0.1:3000/api/public/otel/v1/traces   (OTLP/HTTP protobuf or JSON; gRPC NOT supported)
headers:  Authorization: Basic base64(public_key:secret_key)
          x-langfuse-ingestion-version: 4                    (real-time ingestion in v4)
env form: OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic%20<b64>,x-langfuse-ingestion-version=4   (percent-encode the space)
```
.NET: OpenTelemetry .NET SDK, `OtlpExportProtocol.HttpProtobuf`; it reads `OTEL_EXPORTER_OTLP_HEADERS` even when the
endpoint is set in code. There is no Langfuse .NET SDK: prompts, datasets and scores go through REST with HttpClient.

## Attributes (Langfuse mapping, precedence langfuse.* > gen_ai.* > OpenInference)
- Every span (v4 builds trace fields from observations): `langfuse.session.id`, `langfuse.user.id`, `langfuse.trace.name`,
  `langfuse.trace.tags`, `langfuse.release`, `langfuse.environment`. The demo copies them with `TraceAttributeProcessor`.
- `langfuse.observation.type`: span, generation, embedding, retriever, guardrail, evaluator, chain, tool, agent, event.
  OpenInference `openinference.span.kind` also works (RERANKER becomes SPAN).
- Generation: `gen_ai.request.model`, `gen_ai.usage.input_tokens/output_tokens` (or `llm.model_name`,
  `llm.token_count.*`), `langfuse.prompt.name` + `.version` (links only if that version exists in the project).
- I/O: `langfuse.observation.input/output` (or `input.value/output.value`); JSON strings for structures.
- Level: `langfuse.observation.level` (WARNING on a rejected claim, ERROR on exceptions) + `status_message`.
- Unknown attributes land in `metadata.attributes.*`.

## REST (v4, `events_only` mode)
| Need | Call |
|---|---|
| Read a trace | `GET /api/public/v2/observations?traceId=<id>&fields=core,basic,usage,model,prompt,metadata,io` |
| Prompt version | `POST /api/public/v2/prompts` {type, name, prompt, labels, config}; `GET /api/public/v2/prompts/<name>?label=production` |
| Dataset | `POST /api/public/v2/datasets`; `POST /api/public/dataset-items` {datasetName, id, input, expectedOutput}; `GET /api/public/v2/datasets/<name>` |
| Score | `POST /api/public/scores` {traceId, observationId?, name, value, dataType NUMERIC/BOOLEAN/CATEGORICAL, comment} |
| Read scores | `GET /api/public/v3/scores?traceId=a,b&fields=details,subject` |
| Experiments | write as OTel: `langfuse.experiment.id/.name/.dataset.id` on every span; `langfuse.experiment.item.id`, `.item.root_observation_id` (= root span id), `.item.expected_output` on the root; one trace per item. Read: `GET /api/public/experiments?fromStartTime=...`, `/experiment-items?fromStartTime=...` |
| Model price | `POST /api/public/models` {modelName, matchPattern, unit TOKENS, inputPrice, outputPrice} (cost at ingestion, new data only) |
Gone in v4 (400/404): `GET /api/public/traces[/id]`, `/observations`, `/sessions`, `/scores`, `/v2/scores`, `/metrics`,
`/datasets/<name>/runs`, `/dataset-run-items`; `POST /api/public/dataset-run-items` is a deprecated stub.

## Testing checklist
Offline: off by default; loopback enforcement; hierarchy (one root, all children inside it); types; trace attributes on
every span; no content by default; redaction; error level; export path, content type and headers against a fake
collector; collector down does not slow queries; REST bodies against a fake API; prompt fallback.
Live (`inspect_traces.py`): every trace complete with 12 observations, correct types, parents and time windows, session
on every observation, model + usage on the generation, prompt link for managed prompts, content only when captured, no
secret patterns. `evaluate.py`: experiments, items and scores read back.

## Troubleshooting
- Not healthy after start: `docker compose -p langfuse-portfolio logs langfuse-web --tail 50`; first start runs migrations.
- 401: wrong keys or unencoded header. 400 "events_only": a v1 read endpoint. 404 on prompt: no version with that label.
- Observations missing: ingestion lag; send `x-langfuse-ingestion-version: 4` and poll.
- Generation not linked to the prompt: the prompt name/version does not exist in Langfuse (e.g. the fallback v0).
- Ports 3000/9090 busy: another Langfuse stack is running (stop it).

## Limitations
Single-node Compose (not production); UI not browser-tested; no LLM-as-a-judge (no external LLM); container egress not
network-blocked; tiny deterministic pipeline; Windows + Docker Desktop only tested.
