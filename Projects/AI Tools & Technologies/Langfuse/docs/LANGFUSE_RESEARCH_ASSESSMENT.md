# Langfuse: research assessment

Date: 2026-12-14. Sources are Langfuse's official pages and repository, read on that date; every capability marked
**verified** was exercised in this project or in the Mindora integration. "Documented" means read but not exercised.

Sources: langfuse.com, langfuse.com/docs, github.com/langfuse/langfuse (LICENSE, docker-compose.yml, releases),
langfuse.com/self-hosting/local, langfuse.com/integrations/native/opentelemetry (+ /migration-to-v4, /experiments),
langfuse.com/self-hosting/upgrade/upgrade-guides/upgrade-v3-to-v4, langfuse.com/resources/engineering/opentelemetry-languages,
langfuse.com/docs/api-and-data-platform/features/public-api (observations v2, scores v3, experiments).

## What Langfuse is
An open-source LLM engineering platform: tracing/observability, prompt management, evaluation (scores, LLM-as-a-judge,
annotation queues), datasets and experiments, cost and usage dashboards, playground. Available as Langfuse Cloud or
self-hosted. Current major version: **v4** (latest GitHub tag v4.98.0 on 11 Dec; newest published image 4.97.0, used here).

## Capability findings
| Capability | Finding | Status |
|---|---|---|
| LLM tracing | Traces are groups of observations (span, generation, event, embedding, agent, tool, chain, retriever, guardrail, evaluator) sharing a trace id. | verified |
| OpenTelemetry ingestion | `POST /api/public/otel/v1/traces`, OTLP/HTTP protobuf or JSON, **no gRPC**. Auth: HTTP Basic `public_key:secret_key`. Header `x-langfuse-ingestion-version: 4` for real-time ingestion. | verified (protobuf from Python and .NET, JSON from Node) |
| Attribute mapping | `langfuse.*` first, then `gen_ai.*`, then OpenInference (`input.value`, `llm.model_name`, `llm.token_count.*`) and MLflow. Not in the docs table but observed: `openinference.span.kind` sets the observation type (RERANKER falls back to SPAN). Unknown attributes kept under `metadata.attributes.*`. | verified |
| .NET | No Langfuse .NET SDK (SDKs: Python, JS/TS). Use the OpenTelemetry .NET SDK with `OtlpExportProtocol.HttpProtobuf` and `OTEL_EXPORTER_OTLP_HEADERS`; everything else via REST with HttpClient. Python/JS SDK conveniences (decorators, `propagate_attributes`, experiment runner) do not exist in .NET. | verified (Mindora) |
| Sessions and trace hierarchy | `langfuse.session.id`, `langfuse.user.id`, `langfuse.trace.name`, `langfuse.trace.tags`, `langfuse.release`, `langfuse.environment`. v4 aggregates trace fields from observations, so they must be on **every** span (the demo copies them with a span processor). Parent-child from OTel parent span id. | verified |
| Prompt management | Text and chat prompts, every POST creates a version, labels (`production`, `staging`, custom) move between versions, `latest` is automatic, fetch by label or version. A generation links to a prompt with `langfuse.prompt.name` / `.version` when that version exists in the project. | verified |
| Token usage and cost | Usage from `gen_ai.usage.*` / `llm.token_count.*`; cost from built-in model prices or prices registered with `POST /api/public/models`; computed at ingestion. | verified (illustrative price on `llama3.2:3b`, exact) |
| Datasets | Datasets and items (input, expected output, metadata; upsert by id). | verified |
| Experiments | v4 builds experiment runs from OTel attributes (`langfuse.experiment.*`), one trace per item; read with `GET /api/public/experiments` and `/experiment-items` (fromStartTime required). `POST /api/public/dataset-run-items` is a deprecated compatibility stub. | verified |
| Scores, feedback, annotations | `POST /api/public/scores` (NUMERIC, BOOLEAN, CATEGORICAL; trace, observation, session or run level); read with Scores API v3. UI annotation queues and LLM-as-a-judge evaluators. | API verified; UI and judge documented only |
| Self-hosting | Web (Next.js UI + API), worker, Postgres, ClickHouse, Redis/Valkey, S3-compatible store; Docker Compose for local/single VM, Helm and Terraform for production. | verified (Compose) |
| Deployment requirements | Documented minimum 4 cores, 16 GiB RAM, 100 GiB disk per VM. Measured: 2.2 GB RAM, 4.3 GB images. | verified |
| Licensing | MIT (Expat) except `ee/`, `web/src/ee/`, `worker/src/ee/`, `packages/shared/src/server/ee/` (commercial licence, need a key). Copyright ClickHouse, Inc. All product features MIT since 2025-06-04; enterprise items include audit logs, data retention, project-level RBAC, SCIM, server-side masking. | documented; only MIT parts used |
| Telemetry | `TELEMETRY_ENABLED=false` turns off usage telemetry. | configured |

## v4 breaking changes that matter (observed)
Self-hosted v4 runs in `events_only` mode. These answered 400/404 here: `GET /api/public/traces`,
`/api/public/traces/{id}`, `/api/public/scores`, `/api/public/v2/scores`, `/api/public/datasets/{name}/runs[/...]`,
`/api/public/dataset-run-items`. Replacements: `/api/public/v2/observations`, `/api/public/v3/scores`,
`/api/public/experiments`, `/api/public/experiment-items`. Tutorials and community SDKs written for v2/v3 will fail.

## Feasibility on this machine
31.7 GB RAM (12.8 GB free), 8 cores / 16 threads, 52 GB free on the Docker disk: feasible. Docker Desktop's VM had
15.5 GB and 16 CPUs. The stack used 2.2 GB and 4.3 GB of images. No paid service or external API was used.
