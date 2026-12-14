# Langfuse for Mindora: assessment

> **Portfolio copy.** Original: `Projects/Mindora/observability/langfuse/LANGFUSE_MINDORA_ASSESSMENT.md` (same date). Paths such as `runs/` and `analyze.js` refer to that folder; the scripts are also in `demo/examples/mindora-integration`. The Phoenix comparison is in `docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`.


Date: 2026-12-14. Scope: optional, local, loopback-only tracing of Mindora's query path into a self-hosted Langfuse, on
the synthetic Orion data only. Baseline for comparison: the Arize Phoenix investigation
(`../phoenix/PHOENIX_MINDORA_ASSESSMENT.md`, `PHOENIX_PROJECT_COMPLETION_REPORT.md`).

Every number below is **measured** in this investigation unless it is marked *documented* (taken from Langfuse's
official pages, read 2026-12-14) or *inferred*.

## 1. Summary
- Mindora's existing OpenTelemetry export works with Langfuse **without any change to Mindora's code**. The endpoint is
  set by Mindora's existing `Observability:OtlpEndpoint` option; the auth header comes from the standard
  `OTEL_EXPORTER_OTLP_HEADERS` variable, which the OpenTelemetry .NET SDK 1.21.0 reads (verified: 123 spans arrived from
  the first 9-query smoke run).
- All 27 traces of the 3x9 Orion run arrived complete: 366 observations, one root per trace, 0 orphan parents,
  0 children outside their parent's time window, all 13 expected span names in every trace.
- Langfuse maps Mindora's OpenInference attributes better than its documentation states: `openinference.span.kind`
  becomes the observation type (CHAIN, RETRIEVER, EMBEDDING, GENERATION, GUARDRAIL), and `llm.model_name` plus
  `llm.token_count.*` become model and token usage on all 30 generations.
- Cost is computed only for models Langfuse has a price for. `llama3.2:3b` has none; after registering an
  **illustrative** price, 10/10 generations of a new run carried a cost that matches the token counts exactly.
- Prompt management, datasets, experiments and scores work over the REST API and OTel attributes. Mindora does not use
  them at runtime: its prompts are compiled into the code, and its spans carry no experiment attributes.
- Cost of running it: 6 containers, about 2.2 GB RAM after the runs and 4.3 GB of images, against one Python process
  for Phoenix (about 450 MB working set, measured the same day; see section 9).
- Recommendation (section 12): keep Phoenix as Mindora's default local trace viewer; use Langfuse only when its
  extra product features (prompt registry, human annotation queues, experiment UI, cost dashboards) are the goal.

## 2. Versions and sources
| Item | Value |
|---|---|
| Langfuse images | `langfuse/langfuse:4.97.0`, `langfuse/langfuse-worker:4.97.0` (docker.langfuse.com). GitHub lists v4.98.0 (11 Dec) as latest, but its image tag did not exist when pulled. |
| Dependencies | `postgres:17`, `clickhouse/clickhouse-server:26.3.62.3`, `redis:7`, `cgr.dev/chainguard/minio@sha256:a5d54a78...` |
| Compose source | official `langfuse/langfuse` `docker-compose.yml` (main), hardened as listed in `docker-compose.yml`'s header |
| Mindora build | `D:\dev\phoenix-bin\mindora.dll` sha256 `101f70b2...` (the Phoenix investigation's Release build of the final remediation plus OTel) |
| Mindora OTel | `OpenTelemetry` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.21.0 (unchanged) |
| Data | DeepEval Orion snapshot (`orion-synthetic-20261214.json`, hashes verified on every run), dataset `orion-synthetic-v1.0.1` (sha256 `ae63f13c...`) |
| Machine | Windows 11, i7-11800H (8 cores, 16 threads), 31.7 GB RAM (12.8 GB free at start), 52 GB free on C:, Docker Desktop 29.5.3 (16 CPUs, 15.5 GB for the VM) |

Official sources: langfuse.com/self-hosting/local, langfuse.com/integrations/native/opentelemetry,
langfuse.com/integrations/native/opentelemetry/migration-to-v4, langfuse.com/self-hosting/upgrade/upgrade-guides/upgrade-v3-to-v4,
langfuse.com/docs/evaluation/experiments/experiments-via-opentelemetry, langfuse.com/resources/engineering/opentelemetry-languages,
github.com/langfuse/langfuse (LICENSE, docker-compose.yml, releases).

## 3. Licensing (documented)
- The repository's `LICENSE` is MIT (Expat) for everything except the directories `ee/`, `web/src/ee/`, `worker/src/ee/`
  and `packages/shared/src/server/ee/`, which are under the separate `ee/LICENSE` and need a licence key to run.
  Copyright line: "ClickHouse, Inc." (2023-2026).
- Since 2025-06-04 all product features (including LLM-as-a-judge, annotation queues, prompt experiments, playground)
  are MIT. Enterprise-only: e.g. audit logs, data-retention policies, project-level RBAC, SCIM/organisation APIs,
  server-side masking (lists differ slightly between Langfuse pages).
- Everything used here is MIT core; no licence key was set. Unlike Phoenix's server (Elastic License 2.0, source-available),
  the Langfuse core is OSI-approved open source.

## 4. Deployment feasibility and setup
- *Documented* minimum for a VM: 4 cores, 16 GiB RAM, 100 GiB disk; Docker Compose is "not for production" (no HA,
  scaling or backup); production means the Helm chart or Terraform modules.
- Measured here: all 6 containers healthy about a minute after `up`; memory 1.9 GB idle, 2.2 GB after the runs
  (web 881 MB, ClickHouse 696 MB, worker 414 MB, MinIO 105 MB, Postgres 67 MB, Redis 8 MB); images 4.3 GB on disk;
  volumes 185 MB after about 70 traces (mostly ClickHouse's base footprint: 125 MB).
- Changes to the official compose file: all host ports on 127.0.0.1 (only 3000 and 9090 are published at all),
  `TELEMETRY_ENABLED=false`, `AUTH_DISABLE_SIGNUP=true`, no AI gateway, `restart: "no"`, pinned images, random secrets in a
  git-ignored `.env`, headless creation of the organisation, project, keys and one user.
- Verified: only `127.0.0.1:3000` and `127.0.0.1:9090` listen on the host. Not verified: container egress is not blocked
  at the network level (Docker's default bridge); telemetry is off by configuration and no LLM connection is configured.

## 5. How Mindora is connected
| Setting (process environment of the traced run only) | Value |
|---|---|
| `MINDORA__Observability__Enabled` | `true` (`false` for the baseline) |
| `MINDORA__Observability__OtlpEndpoint` | `http://127.0.0.1:3000/api/public/otel/v1/traces` |
| `MINDORA__Observability__CaptureContent` | `true` for synthetic runs, `false` in the metadata-only run (Mindora's default) |
| `OTEL_EXPORTER_OTLP_HEADERS` | `Authorization=Basic%20<base64(pk:sk)>,x-langfuse-ingestion-version=4` |

The value is percent-encoded per the OTel specification (the space after `Basic`). `x-langfuse-ingestion-version=4`
asks for real-time ingestion (*documented*: without it, data may be delayed up to 10 minutes). Mindora's loopback
check, batch exporter, 2 s export timeout and bounded exit flush apply unchanged. Langfuse supports OTLP over HTTP
only (no gRPC); Mindora already uses HTTP/protobuf.

## 6. Span coverage (only what is instrumented)
| Required stage | Mindora span | Langfuse type | Notes |
|---|---|---|---|
| Query execution | `mindora.query` (root) | CHAIN | 27/27 traces |
| Query routing | `mindora.route` | CHAIN | |
| Lexical retrieval | `mindora.retrieve.lexical` | RETRIEVER | under `mindora.retrieve` |
| Embedding | `mindora.retrieve.embed_query` | EMBEDDING | |
| Vector retrieval | `mindora.retrieve.dense` | RETRIEVER | Qdrant is deliberately unreachable in the isolated runs (as for Phoenix), so it records the failed dense path |
| Fusion | `mindora.retrieve.fusion` | CHAIN | |
| Reranking | `mindora.retrieve.rerank` | SPAN | OpenInference RERANKER has no Langfuse type and falls back to SPAN |
| Context construction | `mindora.context` | CHAIN | |
| LLM generation | `mindora.llm.generate`, `mindora.llm.regenerate` | GENERATION | model and tokens mapped; 30 generations in 27 traces |
| Claim verification | `mindora.claim_gate` (one per draft) | GUARDRAIL | 14 per 9 traces |
| Citation validation | **no own span** | | recorded as attributes of `mindora.response` (`citations`, `citations_out_of_range`, `cited_sources`) |
| Final response | `mindora.response` | GUARDRAIL | |
| (wrapper) | `mindora.retrieve`, `mindora.answer` | RETRIEVER, CHAIN | |

Non-Langfuse attributes (for example `mindora.response.conflicts`, `mindora.llm.eval_ms`) are kept under
`metadata.attributes.*`, and resource attributes under `metadata.resourceAttributes.*`.

## 7. Test results
Runs are in `runs/`; checks with `analyze.js check` and `analyze.js compare`.

| Run | Mode | Queries | Traces in Langfuse | Observations | Result |
|---|---|---|---|---|---|
| `20261214T040450Z-smoke` | on | 9 | 9 | 123 | complete |
| `20261214T040625Z-traced` | on | 27 (3x9) | 27 | 366 (13.56/trace) | complete; 0 orphans, 0 out-of-window children, 0 missing spans |
| `20261214T040825Z-baseline` | off | 27 | 0 (as expected) | | |
| `20261214T041022Z-metadata-only` | meta | 9 | 9 | 122 | complete; **0 observations with input or output** |
| `20261214T041106Z-collector-down` | down | 9 | 0 (as expected) | | answers unaffected |
| `20261214T041437Z-cost-check` | on | 9 | 9 | | 10/10 generations costed |

The collector-down check reports one partial trace: the last spans of the metadata-only run's final query, which ended
inside the 2 s look-back margin of the next run's window. No span of the collector-down run arrived.

- **Connectivity:** OTLP/HTTP protobuf with Basic auth accepted; REST API with the same key pair.
- **Trace completeness and parent-child relationships:** 27/27 traces with exactly one root `mindora.query`, every
  parent present, every child inside its parent's time window (1 ms tolerance).
- **Timestamps and durations** (median over the 27 traced queries, from `langfuse-check.json`): Langfuse keeps the
  OTel start and end times; durations agree with Phoenix's findings (generation dominates; retrieval spans are short
  because the dense probe fails fast against port 9).
- **Token usage:** 30/30 generations with model `llama3.2:3b` and input/output tokens (20,121 in, 1,137 out).
- **Cost:** 0/30 without a price. After `POST /api/public/models` with an illustrative 1e-7 USD input / 2e-7 USD output
  per token, the cost-check run had 10/10 costed generations, total 0.0007465 USD = 6,707 x 1e-7 + 379 x 2e-7. Costs are
  computed at ingestion; earlier traces were not re-checked. The price is not real: Ollama runs locally at no API cost.
- **Prompt management:** `mindora-grounded-answer` v1 (label `staging`) and v2 (label `production`) created; fetching by
  label returned v2 with labels `production, latest`, by version returned v1 (`runs/prompt-management.json`). Mindora
  does not read prompts from Langfuse (its prompts are in code), so this is a capability check, not an integration.
- **Datasets, experiments and scores:** dataset `orion-synthetic-v1.0.1` with the 9 cases. In Langfuse v4 experiments
  are built from OTel attributes (`langfuse.experiment.*`); Mindora's spans have none, so `analyze.js evaluate` replays a
  recorded run as one OTLP/JSON trace per case and scores it. Two experiments: `mindora-traced-20261214T040625Z` and
  `mindora-baseline-20261214T040825Z`, each 9 items; required facts 9/9, expected source cited 9/9, answer-vs-abstain
  9/9 in both. Read back: 1 experiment, 9 items, 36 scores per run. (A first attempt used the legacy
  `POST /api/public/dataset-run-items`, which v4 accepts but does not turn into an experiment, and posted 108 trace-level
  scores on the traced run; they remain in the local instance.)
- **Export reliability:** 27/27 and 9/9 traces delivered; 0 export errors visible to Mindora.
- **Service failure:** with nothing listening on the endpoint, all 9 queries returned the same kind of answers as the
  other runs (7/9 grounded, OR-05 and OR-07 abstain as expected), but each CLI process took about 2.9 s longer
  (mean 7.2 s vs 4.3 s). *Inferred cause:* the bounded flush at process exit (`Tracing.Stop`, 3 s) waiting for the
  failed export; a long-running worker would not see this per query. Phoenix did not measure this case.
- **Privacy and redaction:** metadata-only run: 0 observations with input or output. Content run: 84 observations with
  content, 0 secret-pattern hits; Mindora's own redaction tests (26 `ObservabilityTests`) cover the rules. The Orion data
  contains no secrets, so no redaction marker appeared.
- **Performance overhead:** traced 120.1 s vs untraced 116.9 s for the same 27 queries (+2.7 %, median per query
  4,248 ms vs 4,147 ms). Phoenix measured 115.3 s traced vs 117.2 s untraced. Both differences are within the
  run-to-run variance of a local 3B model, so the export overhead is not distinguishable from noise.

## 8. What Langfuse shows that Phoenix did not
- Generations with model, token usage and (with a price) cost, aggregated per trace, session, user and model in
  dashboards. Phoenix showed tokens too, but no cost for an unknown model either.
- A prompt registry with versions, labels and a link from generation to prompt version (needs the
  `langfuse.prompt.name/version` attributes, which Mindora does not set).
- Experiments compared side by side with scores per item; scores and annotations (human annotation queues in the UI).

## 9. Resource comparison (measured on this machine, 2026-12-14)
| | Phoenix 23.0.0 | Langfuse 4.97.0 |
|---|---|---|
| Processes | 1 Python process | 6 containers |
| Memory | about 450 MB working set after start (Python server 427 MB; see note) | 1.9 GB idle, 2.2 GB after the runs |
| Disk | 661 MB venv; 7.6 MB SQLite after its investigation | 4.3 GB images; 185 MB volumes |
| Needs | Python 3.12 | Docker Desktop (WSL2 VM, here 15.5 GB RAM cap) |

Note: the Phoenix figure is the working set of the Phoenix server process tree measured right after start, without load.

## 10. Defects and gaps observed (none fixed)
1. Citation validation has no span of its own; it is only attributes on `mindora.response`.
2. Rerank is typed SPAN in Langfuse (no reranker type), so it does not stand out in the Langfuse tree.
3. Mindora sets no session, user, release or environment attributes, so Langfuse's session and user views are empty and
   every trace lands in environment `default`.
4. Mindora's resource is built with `ResourceBuilder.CreateEmpty()`, so `OTEL_RESOURCE_ATTRIBUTES` cannot tag a run;
   runs are separated by time window.
5. With the collector down, each CLI query pays about 2.9 s at exit (section 7).
6. Findings from Phoenix still apply (dense probe span without child, claim statuses before superseding-source
   resolution, the appended v1/v2 conflict note, OR-07 answerability) and are visible in Langfuse the same way.

## 11. Limitations of this investigation
- Docker Compose is a single-node test setup, not a production deployment; no backup, HA or upgrade was tested.
- Langfuse UI views (trace tree, dashboards, annotation queue) were not driven by a browser; all checks use the APIs.
- The LLM-as-a-judge evaluators were not used: they need an LLM connection, and no external or paid API is allowed.
  Ollama could be connected through an OpenAI-compatible endpoint, which was not tested.
- One build only; the build-to-build replay that Phoenix did (1.6.1 / RC / final) was not repeated.
- Small corpus (7 chunks), dense retrieval off, 3B model: the same limits as the Phoenix and Ragas work.

## 12. Recommendation
- **Mindora:** keep Phoenix as the default local trace viewer. It is lighter (one process, no Docker), already
  integrated and annotated, and Langfuse adds nothing to the trace tree that Mindora needs today. Keep the Langfuse
  stack as an optional backend: switching costs two environment variables and no code.
- **If Langfuse is adopted later,** the useful small changes would be: set `langfuse.session.id` / `user.id` and
  `deployment.environment` on spans; add a `mindora.citations` span; set `langfuse.observation.type` for rerank;
  register `llama3.2:3b` with a zero price so cost dashboards read 0 rather than empty. None of these was made.
- **Enterprise AI Ops:** Langfuse fits teams that want an open-source (MIT core) LLM engineering platform with prompt
  management, datasets, experiments, human annotation and cost tracking in one place, and can run Postgres, ClickHouse,
  Redis and S3 (Helm/Terraform). Phoenix fits a lighter, trace-first workflow and notebooks; its server licence (ELv2)
  forbids offering it as a managed service. The detailed comparison is in the portfolio project:
  `Projects/AI Tools & Technologies/Langfuse/docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`.
