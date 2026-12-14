---
name: langfuse-observability
description: Use when tracing Mindora (or another OpenTelemetry-instrumented RAG app) with a self-hosted Langfuse: starting or stopping the local Docker stack in observability/langfuse, pointing Mindora's optional OTLP export at Langfuse, tracing the Orion synthetic scenarios, reading observations back through the Langfuse v4 APIs, checking trace completeness and hierarchy, token usage and cost, prompt management, datasets, experiments and scores, or checking that tracing stays local and off by default. Not for changing Mindora's retrieval, grounding or ingestion code, not for Phoenix, Ragas or DeepEval work (use phoenix-observability, ragas-evaluation, deepeval), and never for production data.
license: MIT (this skill). Langfuse core is MIT; its ee/ folders are under a separate commercial licence and are not used.
---

# Langfuse observability for Mindora

Langfuse is an optional second trace backend next to Phoenix. It never changes Mindora's answers and **needs no Mindora
code change**: Mindora's existing OTel export (built for Phoenix) is pointed at Langfuse's OTLP endpoint and the auth
header comes from `OTEL_EXPORTER_OTLP_HEADERS`. Everything lives in `observability/langfuse/`. Findings:
`LANGFUSE_MINDORA_ASSESSMENT.md`; closure: `LANGFUSE_PROJECT_COMPLETION_REPORT.md`; portfolio copy and the Phoenix
comparison: `Projects/AI Tools & Technologies/Langfuse`.

## Pinned versions (verified 2026-12-14)
- `docker.langfuse.com/langfuse/langfuse:4.97.0` and `langfuse-worker:4.97.0` (v4.98.0 was tagged on GitHub but had no image).
- `postgres:17`, `clickhouse/clickhouse-server:26.3.62.3`, `redis:7`, `cgr.dev/chainguard/minio@sha256:a5d54a78...`.
- Docker Desktop with WSL2. Node.js for the scripts (no npm packages). Mindora: OpenTelemetry .NET 1.21.0.

## Architecture (6 containers, one compose project `mindora-langfuse`)
| Service | Role | Host port |
|---|---|---|
| langfuse-web | Next.js UI + public API + OTLP endpoint | 127.0.0.1:3000 |
| langfuse-worker | async ingestion (Redis queue -> ClickHouse) | none |
| postgres | users, projects, keys, prompts, datasets | none |
| clickhouse | observations, scores (OLAP) | none |
| redis | queue and cache | none |
| minio | S3 store for raw events and media | 127.0.0.1:9090 |
Ingestion is asynchronous: a span is queryable a few seconds after export. Scripts poll until counts are stable.

## Rules
1. **Off by default.** Mindora exports nothing unless `MINDORA__Observability__Enabled=true` for that process. The
   Langfuse stack never starts at boot (`restart: "no"`); start and stop it with the scripts.
2. **Local only.** Mindora refuses a non-loopback `OtlpEndpoint`; the stack publishes only 127.0.0.1 ports; telemetry
   (`TELEMETRY_ENABLED=false`) and sign-up are off; no AI gateway, no LLM connection, no cloud account, no paid API.
3. **No content by default.** `CaptureContent=false` sends structure, timing, tokens and attributes only. Turn content on
   only for the synthetic Orion data; Mindora redacts and truncates it.
4. **Secrets** are random, generated once into the git-ignored `.env`. Never commit `.env`, never print keys, never put
   `OTEL_EXPORTER_OTLP_HEADERS` in a global or user environment: pass it only to the traced child process.
5. **Never production.** Use the hash-verified DeepEval Orion snapshot copied to `%TEMP%` (trace-orion.js does this),
   Qdrant on an unused port, receiver on 47874. Never the live database, vault, Qdrant collection or installed app.
6. Do not change Mindora, Phoenix, Ragas or DeepEval code for Langfuse work. Record proposed Mindora changes instead.

## Setup and run
```powershell
cd Projects\Mindora\observability\langfuse
# feasibility first: Docker running, >= 4 cores, >= 8 GB free RAM, ~5 GB free disk for images
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-langfuse.ps1      # first run creates .env
. .\scripts\langfuse-env.ps1                                                         # LANGFUSE_HOST / PUBLIC_KEY / SECRET_KEY
node scripts\trace-orion.js D:\dev\phoenix-bin\mindora.exe 3 on traced              # modes: on | off | meta | down
node scripts\analyze.js check runs\<stamp>-traced                                   # completeness, hierarchy, usage, cost, privacy
node scripts\analyze.js evaluate runs\<stamp>-traced                                # experiment replay + 4 scores per case
node scripts\analyze.js compare runs\<a> runs\<b>                                   # wall clock on/off/down
node scripts\analyze.js prompt                                                      # prompt versioning round trip
node scripts\analyze.js model "llama3.2:3b" 0 0                                     # register a price (0 = local, free)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop-langfuse.ps1       # -RemoveData drops the volumes
```
UI: http://localhost:3000 with `LANGFUSE_INIT_USER_EMAIL` / `_PASSWORD` from `.env`.

## Configuration (traced process only)
```
MINDORA__Observability__Enabled=true
MINDORA__Observability__OtlpEndpoint=http://127.0.0.1:3000/api/public/otel/v1/traces
MINDORA__Observability__CaptureContent=false            # true only for synthetic data
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic%20<base64(pk:sk)>,x-langfuse-ingestion-version=4
```
The header value is percent-encoded (`%20` after Basic). `x-langfuse-ingestion-version=4` gives real-time ingestion.
Langfuse accepts OTLP over HTTP (protobuf or JSON) only; gRPC is not supported.

## Langfuse v4 API facts (self-hosted runs in `events_only` mode)
- Read observations: `GET /api/public/v2/observations?traceId=...&fields=core,basic,usage,model,prompt,metadata,io`
  (cursor paging, max 1000). A trace = observations with one traceId; the root has no `parentObservationId`.
- 404/400 in v4: `GET /api/public/traces[/:id]`, `/observations`, `/sessions`, `/scores`, `/v2/scores`, `/metrics`,
  `/datasets/:name/runs[...]`, `/dataset-run-items`. `POST /api/public/dataset-run-items` is a deprecated stub.
- Scores: write `POST /api/public/scores` (traceId, optional observationId, name, value, dataType NUMERIC | BOOLEAN |
  CATEGORICAL, comment); read `GET /api/public/v3/scores?traceId=a,b&fields=details,subject`.
- Prompts: `POST /api/public/v2/prompts` (each POST = new version; labels move), `GET /api/public/v2/prompts/<name>?label=production`.
- Datasets: `POST /api/public/v2/datasets`, `POST /api/public/dataset-items` (upsert by id), `GET /api/public/v2/datasets/<name>`.
- Experiments are built from OTel attributes, one trace per item: `langfuse.experiment.id`, `.name`, `.dataset.id` on
  every span; `langfuse.experiment.item.id`, `.item.root_observation_id` (= the root's own span id),
  `.item.expected_output` on the root. Read with `GET /api/public/experiments?fromStartTime=...` and `/experiment-items`.
- Model prices: `POST /api/public/models` (modelName, matchPattern, unit TOKENS, inputPrice, outputPrice). Cost is
  computed at ingestion for later observations only.

## Attribute mapping seen with Mindora's spans (measured)
- `openinference.span.kind` -> type: CHAIN, RETRIEVER, EMBEDDING, LLM -> GENERATION, GUARDRAIL; RERANKER -> SPAN.
- `llm.model_name` -> model; `llm.token_count.prompt/completion/total` -> usage; `input.value`/`output.value` -> I/O.
- Other attributes -> `metadata.attributes.*`; resource -> `metadata.resourceAttributes.*`.
- Mindora sets no session, user or environment; every trace is in environment `default`.

## Expected results (baseline 2026-12-14, build 101f70b2)
27 traces / 366 observations for 3x9 queries; 13 span names per trace (`mindora.query`, `.route`, `.retrieve`,
`.retrieve.lexical`, `.retrieve.embed_query`, `.retrieve.dense`, `.retrieve.fusion`, `.retrieve.rerank`, `.context`,
`.answer`, `.llm.generate`, `.claim_gate`, `.response`); 0 orphans; 30 generations with tokens; required facts 9/9.

## Troubleshooting
- `start-langfuse.ps1` times out: `docker compose -p mindora-langfuse logs langfuse-web --tail 50`; ClickHouse needs
  ~30 s on first start (migrations).
- 401 on export: wrong keys, or the header not percent-encoded. 400 "events_only": you used a v1 read endpoint.
- Traces missing right after a run: ingestion is async; wait and re-query (analyze.js polls up to 90 s).
- No cost: the model has no price; register one with `analyze.js model`.
- Collector down: queries still answer; each CLI process waits ~3 s at exit for the bounded flush.
- Port 3000/9090 busy: another Langfuse stack (e.g. the portfolio one) is running; stop it first.

## Limitations
Compose is single-node, not production (no HA, backup, upgrade test). UI not browser-tested. No LLM-as-a-judge (no
external LLM allowed). Mindora has no citation span and no experiment attributes (experiments are replays).
Container egress is not network-blocked. Small synthetic corpus, dense retrieval off.
