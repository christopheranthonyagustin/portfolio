# Demo

| File | Purpose |
|---|---|
| `src/traced_rag/pipeline.py` | deterministic RAG over 5 invented "Orion" documents; 12 OpenTelemetry spans with Langfuse attributes |
| `src/traced_rag/tracing.py` | `start()` / `stop()` (opt-in, loopback only, batch OTLP/HTTP with Basic auth and `x-langfuse-ingestion-version: 4`), `TraceAttributes`, `ExperimentItem`, `TraceAttributeProcessor` |
| `src/traced_rag/langfuse_api.py` | standard-library REST client: prompts, datasets, scores, model prices, observations v2, scores v3, experiments |
| `src/traced_rag/prompts.py` | managed prompt with `{{placeholders}}` and a bundled fallback |
| `src/traced_rag/redaction.py` | redaction rules applied before export |
| `src/traced_rag/evaluation.py` | deterministic evaluator against `examples/evaluation/orion-demo-dataset.json` |
| `src/run_demo.py` | runs 5 questions plus 2 with a figure-misreading model; `--trace`, `--capture-content`, `--managed-prompt`, `--out` |
| `src/inspect_traces.py` | reads a run's traces back and checks them; `--save` writes them as JSON |
| `src/evaluate.py` | seeds the prompt and dataset, runs two experiment variants with scores, reads everything back |
| `config/docker-compose.yml` | the local Langfuse stack (see its header for the changes from upstream) |
| `config/.env.example` | the variables `scripts/langfuse-env.ps1` generates (never commit the real `.env`) |
| `examples/` | see `../examples` |

Run everything with `..\scripts\test.ps1 -Live`, or step by step as in `../docs/INSTALLATION.md`. The demo imports
nothing from Mindora.
