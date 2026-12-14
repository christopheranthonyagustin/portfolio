---
name: phoenix-observability
description: Use when working in the Arize Phoenix portfolio project or tracing Mindora with Arize Phoenix: starting or stopping the local Phoenix server in observability/phoenix, turning on Mindora's optional OpenTelemetry export, tracing the Orion synthetic scenarios, reading spans for the query lifecycle (route, retrieval, fusion, rerank, context, generation, ClaimGate, response), annotating spans, building Phoenix datasets and replay experiments to compare builds, or checking that tracing stays local and off by default. Not for changing Mindora's retrieval, grounding or ingestion code, not for Ragas or DeepEval scoring (use ragas-evaluation or deepeval), and never for production data.
license: Apache-2.0 (workflow ideas adapted from the official Arize Phoenix skills phoenix-tracing and phoenix-experiments bundled with arize-phoenix 23.0.0, see Attribution)
---

# Arize Phoenix observability for Mindora

Phoenix is a diagnostic viewer. It never changes Mindora's answers. Everything Phoenix-related
lives in `observability/phoenix/` (own `.venv`, own SQLite store in `data/`). Findings:
`observability/phoenix/PHOENIX_MINDORA_ASSESSMENT.md`; closure: `PHOENIX_PROJECT_COMPLETION_REPORT.md`.

## Pinned versions (verified installed, 2026-12-14)
- Server: `arize-phoenix==23.0.0` (Elastic License 2.0). Client `arize-phoenix-client==5.0.0`,
  `arize-phoenix-otel==0.17.3`, `openinference-semantic-conventions==0.1.48`. Lock: `requirements.lock.txt`.
- Python 3.12.10 (per-user install; any CPython 3.12 works). Mindora side:
  `OpenTelemetry` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.21.0 in `src/Mindora.App`.

## Rules
1. **Off by default.** Mindora exports nothing unless `Observability:Enabled=true`
   (env `MINDORA__Observability__Enabled=true`). Without it the `Mindora.Rag` ActivitySource has no
   listener and creates no spans.
2. **Local only.** `OtlpEndpoint` must be http(s) on 127.0.0.1, ::1 or localhost, without
   credentials, or tracing stays off with a warning. Phoenix listens on 127.0.0.1 only.
3. **No content by default.** Questions, passages, prompts, claim text and answers are exported
   only with `Observability:CaptureContent=true`. Use that only on the synthetic Orion snapshot.
   Even then the text is redacted (bearer tokens, key=value secrets, provider keys, emails, long
   opaque tokens become `[REDACTED]`) and cut to `MaxContentChars` (default 1000).
4. **Never trace production data with content capture**, and never point a traced run at
   `%LOCALAPPDATA%\Mindora`. Use `scripts/trace-orion.js`, which copies the hash-checked DeepEval
   snapshot to `%TEMP%` and turns Qdrant, receiver, sync and email off.
5. Phoenix telemetry stays off: `PHOENIX_TELEMETRY_ENABLED=false` and
   `PHOENIX_ALLOW_EXTERNAL_RESOURCES=false` (set by `scripts/phoenix-env.ps1`).
6. Ground truth is read only. Create new Phoenix datasets and experiments; never reuse a name
   that belongs to someone else (creating a dataset with an existing name replaces its examples).
7. Tracing must not change behaviour. If a span needs data the pipeline does not expose, record
   the gap; do not change pipeline logic to fill a checklist.

## Commands (PowerShell, from `observability/phoenix`)
```powershell
# one-time setup
py -3.12 -m venv .venv   # any CPython 3.12 (3.12.10 was used)
.venv\Scripts\python.exe -m pip install -r requirements.lock.txt
# server (background; writes data\phoenix.pid and data\server.log)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-phoenix.ps1
Invoke-WebRequest -UseBasicParsing http://127.0.0.1:6006/healthz             # 200
Invoke-RestMethod http://127.0.0.1:6006/arize_phoenix_version                 # 23.0.0
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop-phoenix.ps1
# check telemetry settings resolve to off (same env as the server)
. .\scripts\phoenix-env.ps1; .venv\Scripts\python.exe -I -c "from phoenix.config import get_env_telemetry_enabled as t, get_env_allow_external_resources as e; print(t(), e())"   # False False
```

Build the instrumented Mindora outside `src` (never overwrite the Debug app):
```powershell
dotnet publish ..\..\src\Mindora.App -c Release -o D:\dev\phoenix-bin --artifacts-path D:\dev\phoenix-build-rel -v q
```

Trace the Orion scenarios (9 cases; 3 repeats; project name; add `off` for the untraced baseline):
```powershell
node scripts\trace-orion.js D:\dev\phoenix-bin\mindora.exe 3 mindora-orion
node scripts\trace-orion.js D:\dev\phoenix-bin\mindora.exe 3 baseline-off off
```
Each run writes `runs\<UTC stamp>\` (`responses.jsonl`, `run.json`, `console.log`; `raw\` is gitignored).

Analyse a run (span tree, stage timings, ClaimGate decisions, CODE annotations, dataset, replay experiment):
```powershell
.venv\Scripts\python.exe -I scripts\analyze.py runs\<stamp>
```
Compare builds on that dataset from recorded DeepEval collect runs (no model calls):
```powershell
.venv\Scripts\python.exe -I scripts\compare_builds.py orion-synthetic-v1.0.1-<stamp> "final=..\..\evaluation\deepeval\reports\runs\<run>\responses.jsonl"
```
Tests: `dotnet test ..\..\tests\Mindora.Tests --artifacts-path D:\dev\phoenix-build --filter "FullyQualifiedName~ObservabilityTests"`
(26 tests: off by default, loopback only, hierarchy, correlation, attributes, ClaimGate, content off,
redaction, errors, no behaviour change, OTLP export to a local fake collector, collector down, no files written).

## Span map (source `Mindora.Rag`, OpenInference kinds)
| Span | Kind | Key attributes |
|---|---|---|
| `mindora.query` (root) | CHAIN | `mindora.query.id` (= trace id), `mindora.route`, `mindora.answer.{generator,stage,overridden_stage,grounding_validated,conflicts,rejections}`, `mindora.calls.*` |
| `mindora.route` | CHAIN | `mindora.route.{strategy,reason,forced}` |
| `mindora.retrieve` | RETRIEVER | `mindora.retrieval.{strategy,fallback,dense_available}`, `mindora.grade.*`, `retrieval.documents.N.document.{id,score,metadata}` |
| `mindora.retrieve.lexical` / `.embed_query` / `.dense` / `.fusion` / `.rerank` | CHAIN / EMBEDDING / RETRIEVER / CHAIN / RERANKER | measured durations, candidate counts, `reranker.output_documents` |
| `mindora.context` | CHAIN | passages in/selected, chars used/budget, estimated tokens, answerability |
| `mindora.answer` | CHAIN | parent of LLM and ClaimGate spans |
| `mindora.llm.generate` / `.regenerate` | LLM | `llm.model_name`, `llm.token_count.{prompt,completion,total}`, `llm.invocation_parameters`, Ollama load/eval ms |
| `mindora.claim_gate` | GUARDRAIL | `mindora.gate.{draft,accepted,stage,reason,claims,kept,removed}`, per-claim status, evidence, issues |
| `mindora.response` | GUARDRAIL | citations, out-of-range citations, cited sources, conflict override, final grounding |

Read spans: `Client(base_url="http://127.0.0.1:6006").spans.get_spans_dataframe(project_identifier="mindora-orion")`;
`mindora.*` attributes arrive as one nested dict column `attributes.mindora`.
Annotate: `client.spans.add_span_annotation(span_id=..., annotation_name=..., annotator_kind="CODE", label=..., score=..., sync=True)`.

## Known gaps (do not over-claim)
- ClaimGate spans record the verifier's claim statuses before superseding-source resolution, so a
  claim re-pointed to a newer source still shows `Contradicted` (the same is true of Mindora's own
  diagnostics). Read `mindora.gate.accepted`, `kept` and the answer text together.
- The dense availability probe is not its own span: with Qdrant down about 2.1 s sits inside
  `mindora.retrieve` with no child span.
- Retroactive child spans (route, lexical, fusion, rerank) use measured durations, not live spans.
- Worker jobs (ingestion, embedding sync, email) and MCP tool calls are not instrumented.
- llama3.2:3b with seed 42 is not fully deterministic when Ollama is shared: compare per example.

## Troubleshooting
- Port 6006 already in use: another Phoenix (Mindora's `observability/phoenix` or the portfolio project) is running. Each folder has its own pid file; stop the other one with its own stop script.
- `/healthz` never answers: read `data\server.log.err`; the first start migrates a new SQLite database and is slower.
- Spans missing: the exporter drops spans after its 2 s timeout when Phoenix is down; start Phoenix first, then rerun. Check the project name (`openinference.project.name`).
- Tracing refused: the endpoint is not loopback or has credentials in the URL. That is the intended guard, not a bug.
- Content appears in spans of a run that should be metadata only: the run shares a project with a `CaptureContent` run. Use a new project per run.

## Attribution
Workflow adapted from the Apache-2.0 skills `phoenix-tracing` and `phoenix-experiments`
(oss@arize.com) shipped in `phoenix/server/mcp/skills/` of arize-phoenix 23.0.0. The Phoenix server
is Elastic License 2.0: use it locally; do not offer it to third parties as a hosted or managed service.

## In this portfolio project
Layout: demo code in `demo/src` (`traced_rag/`, `run_demo.py`, `inspect_traces.py`), tests in `tests/`, scripts in `scripts/`, Mindora reference copies in `demo/examples/` (they need the Mindora repository and are not part of the standalone demo).
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 [-WithServer]   # .venv (+ .phoenix-venv, arize-phoenix 23.0.0)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 [-Live]          # 25 offline tests (+ start, trace, read back over REST, stop)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start.ps1                 # / stop.ps1; settings in scripts\phoenix-env.ps1, data in data\
.venv\Scripts\python.exe demo\src\run_demo.py --trace [--capture-content] [--project <name>]
.venv\Scripts\python.exe demo\src\inspect_traces.py --project <name> [--expect-traces 7 --expect-spans-per-trace 8] [--expect-content]
```
The commands in the sections above are the Mindora ones and run from `Projects/Mindora/observability/phoenix` in the Mindora repository. Security, configuration and limitations: `docs/SECURITY.md`, `docs/CONFIGURATION.md`, `docs/LIMITATIONS.md`.
