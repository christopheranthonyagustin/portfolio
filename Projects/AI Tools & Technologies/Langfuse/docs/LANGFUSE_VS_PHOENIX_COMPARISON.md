# Langfuse vs Arize Phoenix for RAG observability

Date: 2026-12-14. Both tools were installed on the same machine (Windows 11, i7-11800H, 32 GB RAM) and fed by the
same Mindora build (`mindora.dll` sha256 `101f70b2...`) with the same optional OpenTelemetry instrumentation, on the
same synthetic Orion data. Evidence:
- Phoenix: `Projects/AI Tools & Technologies/Arize Phoenix` (reports `PHOENIX_PROJECT_COMPLETION_REPORT.md`,
  `PHOENIX_MINDORA_ASSESSMENT.md`, docs `PHOENIX_ASSESSMENT.md`, `SECURITY.md`, `LIMITATIONS.md`).
- Langfuse: this project (`reports/LANGFUSE_MINDORA_ASSESSMENT.md`, `reports/LANGFUSE_PROJECT_COMPLETION_REPORT.md`,
  `docs/LANGFUSE_RESEARCH_ASSESSMENT.md`) and `Projects/Mindora/observability/langfuse/runs`.

Ratings are **for Langfuse relative to Phoenix** in this setup: Better, Equivalent, Weaker, Not supported, Not tested,
Not applicable. "Measured" means observed in these runs; "documented" means taken from the vendor's own pages.

| Area | Phoenix 23.0.0 (evidence) | Langfuse 4.97.0 (evidence) | Langfuse is |
|---|---|---|---|
| Licensing | Server under Elastic License 2.0: source-available, not OSI open source; no hosted/managed-service offering to third parties. Client libraries Apache-2.0. | MIT core (OSI open source); `ee/` folders under a commercial licence and inactive without a key. All product features MIT since 2025-06-04 (documented). | **Better** (fewer restrictions) |
| Self-hosting | `pip install` into a venv, one process, SQLite (or Postgres). Started in seconds. | Docker Compose of 6 services (web, worker, Postgres, ClickHouse, Redis, MinIO); healthy about a minute after `up`. Production needs Helm/Terraform. | **Weaker** (heavier), but production path is better documented |
| Architecture | Single server: UI, OTLP/HTTP and gRPC collector, GraphQL/REST, SQLite. | Web + async worker; Postgres for config, ClickHouse for observations, Redis queue, S3 for raw events. Observations-first data model in v4. | **Not applicable** as a rating: different design goals (Langfuse scales out; Phoenix is simpler) |
| Resource consumption (measured) | ~450 MB RAM after start; 661 MB venv; 7.6 MB data after its investigation. | 1.9 GB RAM idle, 2.2 GB after runs; 4.3 GB images; 185 MB volumes after ~70 traces. | **Weaker** |
| OpenTelemetry | OTLP/HTTP and gRPC; OpenInference conventions native. | OTLP/HTTP only (protobuf or JSON), no gRPC (documented). Mapped OpenInference span kind, model, tokens and I/O from Mindora's spans (measured), plus `gen_ai.*` and `langfuse.*` attributes. | **Equivalent** for Mindora (it uses HTTP/protobuf); Weaker if gRPC is required |
| .NET integration | No .NET SDK; OTel .NET SDK. Mindora needed instrumentation (done for Phoenix). | No .NET SDK (SDKs: Python, JS/TS only). Same OTel instrumentation worked with **zero code change**: endpoint option + `OTEL_EXPORTER_OTLP_HEADERS`. Prompt, dataset, score features need REST calls from .NET. | **Equivalent** |
| Trace visualization | Span tree with OpenInference kinds, documents, retrieval view; used interactively in the Phoenix work. | Trace tree with typed observations, generations, sessions, users; not browser-tested here (API checks only). | **Not tested** (Langfuse UI) |
| RAG observability | Retriever documents rendered (OpenInference `retrieval.documents.*`), 363 spans / 27 traces, annotations on ClaimGate spans. | 366 observations / 27 traces, complete hierarchy (measured); retrieval documents land as flat metadata attributes, rerank shows as plain SPAN. | **Weaker** for retrieval detail; Equivalent for structure |
| Prompt management | Prompt objects exist in Phoenix 23 but were not used in the Phoenix work. | Versioned prompts with labels and generation-to-prompt links; tested via REST (v1/v2, label move, fetch by label/version) and in the demo (generation linked to prompt version). Mindora does not consume prompts. | **Better** (tested feature vs untested) |
| Token and cost tracking | Token counts from `llm.token_count.*`; no cost for the local model. | Tokens on 30/30 generations; cost dashboards; cost for unknown models after registering a price (exact, measured). | **Better** |
| Evaluation | Phoenix evals library and span annotations; the 3B local judge was judged unreliable in the Ragas/DeepEval work; deterministic code annotations used. | Scores (numeric, boolean, categorical) via API, annotation queues and LLM-as-a-judge in the UI (documented; judge not tested, no external LLM allowed). Deterministic scores used (measured: 72 read back). | **Equivalent** for what was tested |
| Dataset management | Dataset created from traced run (`orion-synthetic-v1.0.1-...`). | Datasets with items and expected output via REST; upsert by id (measured). | **Equivalent** |
| Experiment management | 5 experiments incl. 3 build replays (1.6.1 / RC / final) compared. | Experiments built from OTel attributes (v4); 2 experiments replayed and read back via Experiments API (measured); legacy REST dataset runs removed in v4. Build-to-build replay not repeated. | **Equivalent** capability; Not tested for multi-build |
| Privacy | Content off by default in Mindora; loopback; telemetry and external resources disabled; 0 non-loopback connections of the server process (measured). | Same Mindora controls; loopback ports only; telemetry off; sign-up off (measured/configured). Container egress not network-blocked (not verified). | **Equivalent** controls; **Weaker** assurance (egress not verified) |
| Deployment complexity | Low: venv + script. | Medium/high: Docker Desktop, 6 services, secrets for 4 backends, v4 API migration (several v1 read endpoints 404). | **Weaker** |
| Enterprise suitability | Arize AX is the commercial product; Phoenix ELv2 limits managed-service use; single-node by default. | MIT core, Helm/Terraform, SSO and RBAC (some EE), ClickHouse scale, multi-project/org model, audit logs in EE. | **Better** for a shared, multi-team platform |

## What the evidence says
- For **tracing alone**, the two are equivalent for Mindora: same spans, same hierarchy, same token data, overhead
  within noise in both (Phoenix 115.3 s traced vs 117.2 s; Langfuse 120.1 s vs 116.9 s for 27 queries).
- Langfuse's additional value is **product workflow** (prompt registry, cost, scores, annotation, experiments in one
  UI, multi-user), not trace fidelity. Phoenix's value is **lightness and retrieval-aware rendering**.
- Langfuse v4 is moving fast: the v1 read APIs were removed in `events_only` mode and experiments moved from REST to OTel
  attributes. Anything integrating with it must pin a version and use the v2/v3 APIs.

## Recommendation
- **Mindora (single owner, local, privacy-first):** keep Phoenix as the default trace viewer; keep Langfuse as a
  documented optional backend that needs no code change. Adopt Langfuse only if prompt versioning outside the code,
  human annotation or cost dashboards become goals.
- **Enterprise AI Ops (several teams, shared platform):** prefer Langfuse when a central LLM engineering platform is
  wanted (MIT core, Kubernetes deployment, prompts + evals + cost in one place) and the team can operate Postgres,
  ClickHouse, Redis and S3. Prefer Phoenix for lightweight, notebook-style or per-developer tracing and for
  retrieval-heavy debugging, and check ELv2 before offering it as an internal or external managed service.
- Both accept standard OTLP/HTTP, so instrument once with OpenTelemetry and keep the backend swappable, as Mindora does.
