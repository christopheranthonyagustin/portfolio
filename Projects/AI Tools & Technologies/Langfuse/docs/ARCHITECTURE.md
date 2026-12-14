# Architecture

## Components
```
 demo/src (Python 3.12, no Langfuse SDK)                         demo/config/docker-compose.yml (Langfuse 4.97.0)
 +-------------------------------------+   OTLP/HTTP protobuf    +-------------------------------------------+
 | traced_rag.pipeline   (12 spans)    |  Basic auth, v4 header  | langfuse-web  127.0.0.1:3000             |
 | traced_rag.tracing    (opt-in,      | ----------------------> |  UI, public REST API, /api/public/otel    |
 |   loopback only, batch export,      |                         |        | enqueue                          |
 |   trace + experiment attributes)    |   REST (stdlib urllib)  |        v                                  |
 | traced_rag.langfuse_api             | <---------------------> | redis (queue)  -> langfuse-worker         |
 |   prompts, datasets, scores,        |                         |                     | writes              |
 |   observations v2, scores v3,       |                         | postgres: org, project, keys, prompts,    |
 |   experiments                       |                         |           datasets                        |
 | traced_rag.prompts (managed prompt  |                         | clickhouse: observations, scores          |
 |   + bundled fallback)               |                         | minio (S3) 127.0.0.1:9090: raw events,    |
 | traced_rag.redaction                |                         |           media                           |
 +-------------------------------------+                         +-------------------------------------------+
```
Only ports 3000 and 9090 are published, both on 127.0.0.1. The other services talk on the compose network.

## Query pipeline and spans
`rag.query` (chain, root) has 11 children, all direct:

| Span | Langfuse type | What it records |
|---|---|---|
| `rag.route` | span | strategy (`direct` / `hybrid`) |
| `rag.retrieve.lexical` | retriever | term-overlap candidates (ids and scores as output when content is on) |
| `rag.embed` | embedding | deterministic 32-dim hashed bag-of-words; model `hashed-bow-32`, input tokens |
| `rag.retrieve.vector` | retriever | cosine candidates |
| `rag.fusion` | span | reciprocal rank fusion (k=60); counts per source |
| `rag.rerank` | span | superseded sources sink; top-k, dropped count |
| `rag.context` | span | passage count and characters |
| `rag.generate` | generation | model `extractive-demo-v1`, token usage, model parameters, prompt name and version, compiled prompt as input |
| `rag.claim_gate` | guardrail | figures, negation and wording must be backed by the cited passage; level WARNING on rejection |
| `rag.citations` | evaluator | every `[n]` must point at a non-superseded passage in the context |
| `rag.response` | span | citations and grounded flag |

Trace-wide attributes (`langfuse.session.id`, `user.id`, `trace.tags`, `trace.name`, `release`, `environment`) are set by
`TraceAttributes` and copied onto every span by `TraceAttributeProcessor`, because Langfuse v4 aggregates trace fields
from observations. `ExperimentItem` adds `langfuse.experiment.*` to every span and the item identity to the root span.

## Data flow in Langfuse v4
1. The web service accepts the OTLP batch, stores the raw event in S3 and enqueues it in Redis.
2. The worker converts spans to observations and writes them to ClickHouse (seconds; the scripts poll).
3. Reads use the v2 Observations API, the v3 Scores API and the Experiments API (`events_only` mode: the v1 trace,
   observation and score reads are gone).

## Same design in Mindora
Mindora (.NET) uses its own `ActivitySource "Mindora.Rag"` with OpenInference attributes and an OTLP/HTTP exporter
that is off by default and loopback-only. Langfuse accepts those spans unchanged; see `reports/LANGFUSE_MINDORA_ASSESSMENT.md`.
The demo uses `langfuse.*` attributes instead, to show the richer mapping a new integration can use.
