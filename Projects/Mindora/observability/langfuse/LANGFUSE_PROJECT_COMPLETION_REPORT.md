# Langfuse investigation: completion report

Date: 2026-12-14. **Status: COMPLETE** for the Mindora integration and tests. The recommendations are listed, not
implemented. No other roadmap tool (n8n or later) was started.

## Final status
A self-hosted Langfuse 4.97.0 runs locally in Docker, loopback-only and off by default (started and stopped by script).
Mindora traces into it through its existing optional OpenTelemetry export, with **no change to Mindora's code, config or
install**. The 9 synthetic Orion scenarios were traced (3 repeats), checked for completeness, hierarchy, timing, tokens,
cost, privacy and failure behaviour, compared with tracing off, and replayed as two scored Langfuse experiments.
The assessment is in `LANGFUSE_MINDORA_ASSESSMENT.md`. The portfolio project is
`Projects/AI Tools & Technologies/Langfuse`, with the Phoenix comparison in its `docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`.

## Versions
- Langfuse web and worker 4.97.0 (MIT core; `ee/` folders unused, no licence key). GitHub's latest tag v4.98.0 had no image yet.
- Postgres 17, ClickHouse 26.3.62.3, Redis 7, MinIO (Chainguard, pinned by digest).
- Mindora side unchanged: OpenTelemetry .NET 1.21.0, build `D:\dev\phoenix-bin` (`mindora.dll` sha256 `101f70b2...`).
- Node.js (already installed) for the scripts; no new packages.

## Feasibility check before deployment
Measured first: 31.7 GB RAM (12.8 GB free), 8 cores / 16 threads, 52 GB free on C: (Docker's disk) and 80 GB on D:.
Documented minimum for Langfuse is 4 cores and 16 GiB. Result: feasible. Actual cost: 4.3 GB of images, 2.2 GB RAM.

## Installation
```powershell
cd Projects\Mindora\observability\langfuse
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-langfuse.ps1   # creates .env with random secrets on first run
. .\scripts\langfuse-env.ps1
```

## Results (details in the assessment, section 7)
| Check | Result |
|---|---|
| Connectivity (OTLP/HTTP protobuf, Basic auth) | pass |
| Trace completeness | 27/27 traces, 366 observations, 13 expected spans in every trace |
| Parent-child, timestamps | 0 orphans, 0 children outside the parent window |
| Token usage | 30/30 generations with model and tokens |
| Cost | none without a price; 10/10 with an illustrative price, exact |
| Prompt management | create, version, label, fetch: pass (not consumed by Mindora) |
| Datasets, experiments, scores | 2 experiments x 9 items, 72 scores read back |
| Export reliability | 0 lost traces |
| Service down | answers unaffected; +2.9 s per CLI process at exit |
| Privacy | content off: 0 observations with content; content on: 0 secret patterns |
| Overhead | 120.1 s traced vs 116.9 s untraced (27 queries, within model variance) |
| Mindora tests | none needed: no Mindora file changed (`git diff` of `src/` is empty on this branch) |

Span coverage: query, routing, lexical, embedding, vector (dense), fusion, rerank, context, LLM generation, claim gate and
final response are real spans. Citation validation has no span of its own (attributes on `mindora.response`).

## Security and isolation
- Only 127.0.0.1:3000 and 127.0.0.1:9090 listen on the host; Postgres, Redis, ClickHouse and the worker publish no port.
- Telemetry off, sign-up off, no AI gateway, no LLM connection, no paid or external API.
- Secrets are random, local and only in the git-ignored `.env`; the auth header goes only into the traced child process.
- Production was not touched: runs used temp copies of the hash-verified synthetic snapshot; Qdrant was pointed at an
  unused port; the live database, vault, Qdrant collection and installed app were not used.
- Ragas, DeepEval and Phoenix code were not modified. Phoenix was started once for 1 minute to measure its memory.

## Skill
`Projects/Mindora/.claude/skills/langfuse-observability/SKILL.md`, with a copy in the portfolio project.

## Known limitations
Docker Compose single node; UI not driven by a browser; no LLM-as-a-judge; one build; container egress not blocked at
the network level; small synthetic corpus with dense retrieval off. See assessment sections 10 and 11.

## Deferred
The optional Mindora changes in assessment section 12 (session/user/environment attributes, citation span, rerank type,
zero-price model registration), if Langfuse is ever adopted.
