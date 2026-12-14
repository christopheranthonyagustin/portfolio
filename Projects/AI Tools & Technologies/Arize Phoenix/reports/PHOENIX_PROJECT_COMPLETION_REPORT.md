# Arize Phoenix investigation: completion report

> **Portfolio copy.** This is the original report from the Mindora investigation, unchanged below this note. Paths refer to `Projects/Mindora/observability/phoenix` in the Mindora repository, and to the portfolio layout of commit `f5ee75e5` (`demo/tests`, `examples/...`). The portfolio folder was recovered and reorganized on 2026-12-14; see [PHOENIX_PORTFOLIO_RECOVERY_REPORT.md](PHOENIX_PORTFOLIO_RECOVERY_REPORT.md).

Date: 2026-12-14. **Status: COMPLETE.** The recommendations are listed, not implemented. Langfuse was not started.

## Final status
Phoenix is installed locally and isolated. Mindora has optional OpenTelemetry instrumentation that is off by default. The 9 synthetic Orion scenarios were traced, analysed, annotated and compared across builds. The assessment is in `PHOENIX_MINDORA_ASSESSMENT.md`. The portfolio copy is at `Projects/AI Tools & Technologies/Arize Phoenix`.

## Phoenix version
- `arize-phoenix` 23.0.0 (Elastic License 2.0) and `arize-phoenix-client` 5.0.0.
- `arize-phoenix-otel` 0.17.3 and `arize-phoenix-evals` 5.0.0.
- `openinference-semantic-conventions` 0.1.48 and `opentelemetry-sdk` 1.46.1.
- 149 pinned packages are listed in `requirements.lock.txt`.
- Mindora side: `OpenTelemetry` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.21.0.

## Environment details
- Windows 11, Python 3.12.10, .NET 10, Ollama llama3.2:3b (already installed; no model downloaded).
- Phoenix runs on 127.0.0.1:6006 for HTTP and OTLP/HTTP, and 127.0.0.1:4317 for OTLP/gRPC. Its storage is SQLite in `observability/phoenix/data`.
- The Phoenix settings come from `scripts/phoenix-env.ps1`:
  - `PHOENIX_TELEMETRY_ENABLED=false`
  - `PHOENIX_ALLOW_EXTERNAL_RESOURCES=false`
  - `PHOENIX_DISABLE_MODEL_COST_AUTO_UPDATE=true`
  - 30-day retention

## Installation method
```powershell
py -3.12 -m venv .venv   # any CPython 3.12 (3.12.10 was used)
.venv\Scripts\python.exe -m pip install -r requirements.lock.txt
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-phoenix.ps1
```
The venv is separate from the Ragas and DeepEval venvs. Nothing is installed globally.

## Mindora instrumentation details
- **Core: `src/Mindora.Core/Observability/MindoraTelemetry.cs`.**
  - `ActivitySource "Mindora.Rag"`, OpenInference span kinds, content helpers, document lists and redaction (`TelemetryRedaction`).
  - Core and Infrastructure have no OpenTelemetry package dependency.
- **Spans in `QueryEngine` (`AgenticRag.cs`):** query, route, retrieve, context, answer, LLM generate and regenerate, ClaimGate for each draft, response.
- **Spans in `HybridRetriever.cs`:** lexical, embed query, dense, fusion, rerank.
- **`OllamaClient.cs`:** token counts and Ollama timings on LLM spans.
- **App:**
  - `src/Mindora.App/Tracing.cs` sets up the TracerProvider. It is created only when `Observability:Enabled` is true and the endpoint is loopback. It exports OTLP/HTTP protobuf through a batch processor with a 2 s timeout, and flushes with a bounded wait at exit.
  - `Program.cs` hooks tracing into the CLI and the worker.
- **Options:** `MindoraOptions.Observability` (`Enabled`, `OtlpEndpoint`, `ProjectName`, `CaptureContent`, `MaxContentChars`, `ExportTimeoutMs`).
- **Base and branch:** the instrumentation builds on the final remediation (`cf6d44b0`). The Phoenix branch therefore also carries the two remediation commits. With tracing off, query behaviour is unchanged (tested).

## Trace scenarios executed
- **Build:** `D:\dev\phoenix-bin` (Release; `mindora.dll` sha256 `101f70b2...12a9`).
- **Data:** the DeepEval Orion snapshot, hash-checked and copied to `%TEMP%`.
- **Isolation settings:**
  - Qdrant at `127.0.0.1:9`
  - receiver on port 47873
  - sync and email off
- **Runs:**

  | Run | Tracing | Content capture | Phoenix project |
  |---|---|---|---|
  | `runs/20261214T025119Z` | on | on (synthetic data) | `mindora-orion` |
  | `runs/20261214T025545Z` | off (baseline) | not applicable | none |

  Each run asked all 9 cases (OR-01 to OR-09) 3 times.
- **Phoenix contents after the runs:**
  - 27 traces and 363 spans
  - CODE annotations on every root and ClaimGate span (63 per analysis pass)
  - dataset `orion-synthetic-v1.0.1-20261214T025119Z`
  - 5 experiments: 2 replays of this run (the analysis script was run twice) and 3 build replays (1.6.1 base, remediation RC and final RC)
- **Other projects in the same Phoenix instance:**
  - `mindora-orion-smoke` (3 traces)
  - 7 traces in `mindora-orion` from a first attempt that failed on a read-only snapshot copy (now handled by the script)
  - `traced-rag-demo` (the portfolio demo)

## Evidence and findings
- Required facts passed 27/27 with tracing on and 27/27 with tracing off.
- Traced repeats were identical. In the untraced run, OR-08 (repeats 2 and 3) and OR-09 (repeat 1) were worded differently: model variance, not tracing.
- Total time for the 27 queries: 115.3 s with tracing and 117.2 s without.
- Build replay (required facts): 1.6.1 6/9, remediation RC 8/9, final RC 9/9.
- Defects and gaps observed, none fixed:
  1. The retrieval span holds about 2.1 s with no child span: the dense availability probe when Qdrant is down.
  2. ClaimGate spans and diagnostics show claim statuses from before superseding-source resolution (OR-04).
  3. The unrelated API v1/v2 conflict note is appended to every answer.
  4. A self-referential "another passage states otherwise" issue appears (OR-02).
  5. Answerability marks OR-07 as sufficient, which costs 2 LLM calls before it abstains.
- Details are in the assessment, sections 6 to 9.

## Security and isolation verification
- Tracing is off by default, the endpoint must be loopback, and content is off by default. All three are tested.
- Redaction is tested: secrets, keys, emails and long tokens are removed, and error messages are redacted.
- The Phoenix server process had 0 non-loopback TCP connections. Telemetry and external resources resolve to False.
- Production was not used. The live database, live Qdrant collection, vault and installed app were not touched; trace runs used temp copies, and the snapshot hashes were verified before each run.
- No secrets are in any committed file. `data/`, `.venv/` and `runs/*/raw/` are gitignored.

## Offline test results
- Mindora `ObservabilityTests`: 26/26.
- Mindora full suite without real services: 632/632 on the Phoenix branch.
- Portfolio demo (`demo/tests`): 25/25, using an in-memory exporter and a local fake collector.

## Skill location
`Projects/Mindora/.claude/skills/phoenix-observability/SKILL.md`. It is project-local, not a global plugin. A copy for the portfolio project is in `Projects/AI Tools & Technologies/Arize Phoenix/.claude/skills/phoenix-observability/SKILL.md`.

## Known limitations
See assessment section 12:
- no spans for MCP, the receiver, worker jobs or the dense probe;
- retroactive child spans;
- claim statuses recorded before resolution;
- content capture is all or nothing;
- a 7-chunk corpus with dense retrieval off;
- no LLM judge;
- old builds compared by answer replay only.

## GitHub publication details
- Repository: `https://github.com/christopheranthonyagustin/portfolio`.
- Branch: `claude/project-thread-ub4gb2`, based on `origin/claude/project-thread-d6tuy2` (`2f2be059`), which already holds the Ragas and DeepEval work.
- Commit message: `feat(portfolio): add Arize Phoenix Mindora observability project`.
- No force-push, no merge and no pull request. The pushed SHA is recorded in `PROJECT_STATE.md` and in the thread report.

## Deferred work
- The recommendations in assessment section 14.
- Instrumenting MCP and worker paths, if production metadata-only tracing is wanted.
- Deciding whether the Phoenix branch, which also carries the remediation commits, should be merged.
- Langfuse and any next roadmap tool, to be started separately by the owner.
