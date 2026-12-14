# RAG observability with Arize Phoenix

A local, privacy-first approach to tracing a retrieval-augmented generation (RAG) pipeline with **OpenTelemetry**, **OpenInference** span conventions and **Arize Phoenix**. It was applied to **Mindora**, a local .NET RAG system over a personal knowledge vault. The project also ships a small **independent demo** (Python) that shows the same approach without Mindora.

| | |
|---|---|
| Status | Phoenix investigation complete (2026-12-14). Portfolio folder recovered and re-verified standalone on 2026-12-14 ([reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md](reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md)) |
| Stack | Arize Phoenix 23.0.0 (local, SQLite), OpenTelemetry .NET 1.21.0, OpenTelemetry Python 1.46.1, OpenInference semantic conventions 0.1.48, Python 3.12, .NET 10 |
| Tested against | Mindora on a 9-case synthetic benchmark ("Orion", invented data); the demo's own synthetic corpus |
| Not tested against | any enterprise system. Stolt-Nielsen use is a documented future possibility only ([docs/ENTERPRISE_REUSE.md](docs/ENTERPRISE_REUSE.md)) |
| Headline | Phoenix located where each answer was decided (route, retrieval, context, draft, ClaimGate, response) and found an untraced 2.1 s in retrieval and 5 defects that the Ragas and DeepEval scores did not show. Tracing changed no answers: required facts passed 27/27 with tracing on and 27/27 with it off. |

## Contents
- [Problem](#problem)
- [Approach](#approach)
- [Independent demo](#independent-demo)
- [Mindora integration](#mindora-integration)
- [What Phoenix showed](#what-phoenix-showed)
- [Reusing this approach in another application](#reusing-this-approach-in-another-application)
- [Installation and execution (Windows)](#installation-and-execution-windows)
- [Layout](#layout)
- [License and attribution](#license-and-attribution)

## Problem
Evaluation scores (Ragas, DeepEval) say whether an answer is good, but not why. A RAG answer can fail in several places, and the same wrong answer can come from any of them:
- routing
- retrieval
- ranking
- context assembly
- generation
- a verification gate
- citation handling
- infrastructure

Without per-stage visibility, debugging means re-running with print statements.

## Approach
1. **Instrument with the platform's own tracing API.** In .NET this is `System.Diagnostics.Activity`; in Python it is the OpenTelemetry API. Use OpenInference span kinds (CHAIN, RETRIEVER, RERANKER, EMBEDDING, LLM, GUARDRAIL) and attributes (`retrieval.documents.N.document.*`, `llm.token_count.*`, `input.value`, `output.value`).
2. **Export with standard OTLP/HTTP** to a local Phoenix. The application has no Phoenix dependency, so any OTLP collector works.
3. **Make it safe by default:**
   - off unless enabled;
   - loopback endpoints only;
   - metadata only unless content capture is turned on, and then redacted and truncated;
   - a background batch exporter with a short timeout, so a collector that is down never slows a query.
4. **Analyse without an LLM judge.** Read spans with `phoenix-client`, attach deterministic CODE annotations, build a dataset and run replay experiments to compare builds.

Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Technology assessment (version, license, OTLP endpoints, settings verified in the installed package): [docs/PHOENIX_ASSESSMENT.md](docs/PHOENIX_ASSESSMENT.md). Installation, configuration, security and limitations each have their own page in [docs/](docs).

## Independent demo
[demo/](demo/README.md) (code in `demo/src`, tests in `tests/`) is a deterministic RAG pipeline (route, retrieve, rerank, context, generate, claim gate, respond) over five invented documents. It has no model, database or network dependency. It is instrumented exactly like Mindora.
- `python demo\src\run_demo.py --trace` sends its traces to a local Phoenix, and `python demo\src\inspect_traces.py` reads them back over Phoenix's REST API and checks them.
- `python -m pytest` (from the project root) runs 25 offline tests with an in-memory exporter and a fake local collector. The tests cover:
  - off by default and loopback-only endpoints
  - span hierarchy and OpenInference attributes
  - claim-gate rejection
  - no content by default, and redaction
  - error spans
  - no behaviour change
  - OTLP export
  - an unreachable collector
  - an evaluator that catches a supported but off-question answer

## Mindora integration (optional, needs the Mindora repository)
Nothing in this section is needed to run the demo or the tests. Code excerpts are in [demo/examples/mindora-integration](demo/examples/mindora-integration):
- `MindoraTelemetry.cs`: the ActivitySource, span-kind constants, content and document helpers, and redaction.
- `Tracing.cs`: TracerProvider setup with the loopback check and a bounded shutdown.
- `config.example.json`: the configuration keys.

Eleven Mindora stages are traced:

| Span | Kind |
|---|---|
| query | CHAIN |
| route | CHAIN |
| retrieve | RETRIEVER |
| lexical | RETRIEVER |
| embed query | EMBEDDING |
| dense | RETRIEVER |
| fusion | CHAIN |
| rerank | RERANKER |
| context | CHAIN |
| generate and regenerate | LLM |
| ClaimGate (per draft) | GUARDRAIL |
| response | GUARDRAIL |

Phoenix settings and start/stop scripts are in [scripts/](scripts). The Mindora trace-run and analysis scripts are in [demo/examples/evaluation](demo/examples/evaluation); they need a Mindora build and the Phoenix project it filled, so they are reference copies here, not part of the standalone demo. Real span trees from the synthetic run are in [demo/examples/traces](demo/examples/traces).

## What Phoenix showed
The full case study is in [docs/MINDORA_CASE_STUDY.md](docs/MINDORA_CASE_STUDY.md) and the assessment in [reports/PHOENIX_MINDORA_ASSESSMENT.md](reports/PHOENIX_MINDORA_ASSESSMENT.md).
- **The whole lifecycle in one trace:** about 13 spans per question, correlated by one trace id.
- **Where the time goes:**
  - LLM generation: 0.7 to 1.3 s
  - ClaimGate: about 150 ms
  - response checks: about 45 ms
  - context assembly: 2 ms
  - **retrieval: 2.17 s, of which about 2.1 s had no child span.** It was the vector-store availability probe against a stopped Qdrant.
- **Why a draft was rejected:** per-claim status, evidence chunk and issue on each ClaimGate span. In OR-02, the model's wrong claim was rejected, and Mindora answered from the source sentences.
- **What an unanswerable question costs:** 3 gate rejections, 2 LLM calls and twice the tokens before Mindora correctly abstained.
- **Instrumentation fidelity matters:** in OR-04, ClaimGate spans record claim statuses from before a "superseded by a later source" resolution, so a kept claim reads as `Contradicted`.
- **Builds compared as experiments** on one dataset (required facts): 1.6.1 6/9, remediation RC 8/9, final RC 9/9.

## Reusing this approach in another application
1. Wrap each pipeline stage in a span from your own tracer, named `<app>.<stage>`. Set `openinference.span.kind` on each.
2. Put the decision on the span, not only the result: route reason, candidate counts, kept and rejected counts, gate stage, and claim statuses.
3. Keep content out by default. Add one `capture_content` switch and one redaction function, and use them for every text attribute.
4. Configure one OTLP/HTTP exporter (batch, short timeout) behind an `enabled` flag and a loopback check.
5. Run Phoenix locally with telemetry and external resources off (`scripts/phoenix-env.ps1`).
6. Compare versions by building a Phoenix dataset from your test questions, then running each version (or replaying its recorded answers) as an experiment with deterministic evaluators.

The demo is the minimal template: copy `demo/src/traced_rag/tracing.py` and `redaction.py`, then wrap your own stages the way `pipeline.py` does.

## Installation and execution (Windows)
Full steps and troubleshooting: [docs/INSTALLATION.md](docs/INSTALLATION.md). In short, from the project root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1              # .venv for the demo and tests
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1               # 25 offline tests, no server
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 -WithServer  # also .phoenix-venv with arize-phoenix 23.0.0
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 -Live         # start Phoenix, trace the demo, read the traces back, stop
```

To look at the traces yourself:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start.ps1
.venv\Scripts\python.exe demo\src\run_demo.py --trace
start http://127.0.0.1:6006
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop.ps1
```

## Layout
| Path | Contents |
|---|---|
| `demo/src/` | independent traced RAG demo (`traced_rag/`, `run_demo.py`, `inspect_traces.py`) |
| `tests/` | 25 offline tests for the demo |
| `requirements.txt` | demo and test dependencies |
| `requirements-phoenix.lock.txt` | the pinned Phoenix server environment from the Mindora investigation (149 packages) |
| `scripts/` | `setup.ps1`, `start.ps1`, `stop.ps1`, `test.ps1`, `phoenix-env.ps1` (safe Phoenix settings) |
| `demo/examples/mindora-integration/` | Mindora's tracing code and configuration example (optional, needs Mindora) |
| `demo/examples/evaluation/` | Mindora trace run, analysis, build comparison and span-tree scripts (optional, needs Mindora) |
| `demo/examples/traces/` | span trees and the analysis table from the synthetic Mindora run |
| `docs/` | architecture, installation, configuration, security, Phoenix assessment, limitations, case study, enterprise reuse, license notes |
| `reports/` | Mindora assessment, completion report, portfolio recovery report |
| `.claude/skills/phoenix-observability/` | the project-specific Claude Code skill |

## License and attribution
- **Phoenix:** Elastic License 2.0. You may run it locally; you may not offer it to third parties as a hosted or managed service.
- **OpenTelemetry, OpenInference and the Phoenix client and skills:** Apache-2.0.
- The demo and examples are the author's own work. No open-source license has been chosen for them yet; see [LICENSE](LICENSE).

Full notes: [docs/LICENSE_AND_ATTRIBUTION.md](docs/LICENSE_AND_ATTRIBUTION.md).
