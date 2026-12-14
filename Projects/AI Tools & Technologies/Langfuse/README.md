# RAG observability with Langfuse

A self-contained portfolio project that traces a small Retrieval-Augmented Generation pipeline into a **self-hosted,
loopback-only Langfuse 4.97.0** with plain OpenTelemetry, and uses Langfuse's prompt management, datasets,
experiments and scores through its REST API. No Langfuse SDK, no cloud account, no paid or external API, synthetic data only.

It is the second step of an AI tools roadmap. The first was Arize Phoenix
(`../Arize Phoenix`); both were also connected to **Mindora**, the author's local RAG application, and compared on the
same data: see [`docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`](docs/LANGFUSE_VS_PHOENIX_COMPARISON.md) and
[`reports/LANGFUSE_MINDORA_ASSESSMENT.md`](reports/LANGFUSE_MINDORA_ASSESSMENT.md).

## What it shows
- **Tracing over OTLP/HTTP:** a 12-span query (route, lexical and vector retrieval, embedding, fusion, rerank, context,
  generation, claim gate, citation check, response) typed for Langfuse (`retriever`, `embedding`, `generation`,
  `guardrail`, `evaluator`), with sessions, users, tags and release on every span.
- **Privacy by default:** tracing off unless asked, loopback hosts only, no content unless `--capture-content`,
  redaction of secrets and e-mail addresses, export that cannot block a query.
- **Prompt management:** the answer prompt lives in Langfuse (versioned, labelled `production`); each generation is
  linked to the prompt version that produced it; a bundled fallback keeps the pipeline working when Langfuse is down.
- **Token usage** on generations and embeddings.
- **Datasets and experiments:** a 5-item synthetic dataset run through two variants (a correct extractive generator and
  one that misreads figures), recorded as Langfuse v4 experiments through OTel attributes, with deterministic scores
  (required facts, claim-gate acceptance, answer-vs-abstain) and a categorical annotation, read back via the
  Experiments and Scores v3 APIs.
- **Langfuse v4 specifics** that tutorials miss: `events_only` mode, the v2 Observations and v3 Scores APIs, and
  experiments written as OTel attributes instead of `dataset-run-items`.

## Quick start (Windows, PowerShell)
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 -PullImages   # .venv + random local secrets + images
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1                # 39 offline tests, no server
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 -Live          # starts Langfuse, runs everything, stops it
```
Requirements and manual steps: [`docs/INSTALLATION.md`](docs/INSTALLATION.md). UI: http://localhost:3000 (login in
`demo/config/.env`, created by setup).

## Results (2026-12-14, clean copy of this folder)
- Offline: 39/39 tests (in-memory exporter, fake local collector, fake Langfuse API).
- Live: 7/7 metadata-only traces and 7/7 content traces complete (12 observations each, correct types, hierarchy,
  session, token usage; content traces linked to prompt `orion-answer` v1); experiments `extractive` (required facts
  0.80, behaviour 4/5) and `wrong-figures` (0.40, 2/5) with 10/10 items and 40/40 scores read back.
  Details: [`reports/LANGFUSE_PROJECT_COMPLETION_REPORT.md`](reports/LANGFUSE_PROJECT_COMPLETION_REPORT.md).

## Layout
| Path | Contents |
|---|---|
| `demo/src/traced_rag/` | `pipeline.py` (traced RAG), `tracing.py` (opt-in OTLP exporter, trace and experiment attributes), `langfuse_api.py` (stdlib REST client), `prompts.py`, `redaction.py`, `evaluation.py` |
| `demo/src/` | `run_demo.py`, `inspect_traces.py`, `evaluate.py` |
| `demo/config/` | `docker-compose.yml` (hardened Langfuse stack), `.env.example` |
| `tests/` | offline tests |
| `scripts/` | `setup.ps1`, `start.ps1`, `stop.ps1`, `test.ps1`, `langfuse-env.ps1` |
| `examples/` | synthetic traces read back from Langfuse, the managed prompt, the evaluation dataset and an experiment result |
| `docs/` | architecture, installation, configuration, security, research assessment, Phoenix comparison, limitations |
| `reports/` | Mindora assessment and completion report |
| `.claude/skills/langfuse-observability/` | reusable Claude Code skill |

## License
See [`LICENSE`](LICENSE): the author's own files are all rights reserved for now; Langfuse is MIT except its `ee/` folders,
which are not used.
