# Independent demo: a traced RAG pipeline

This is a deterministic RAG pipeline over five invented documents. It has no model, database or network dependency. Its stages are route, retrieve, rerank, context, generate, claim gate and respond. It is traced exactly like Mindora, with OpenTelemetry spans and OpenInference attributes, and exports to a local Arize Phoenix only when asked. It imports no Mindora code.

| File | Purpose |
|---|---|
| `src/traced_rag/pipeline.py` | the pipeline and its spans; the generator is injectable, so a "wrong-figure model" can be simulated |
| `src/traced_rag/tracing.py` | opt-in OTLP/HTTP setup: loopback check, batch processor, bounded shutdown |
| `src/traced_rag/redaction.py` | redaction applied to every exported text attribute |
| `src/traced_rag/evaluation.py` | deterministic expected-fact evaluator (no LLM judge) |
| `src/run_demo.py` | runs 5 questions, plus 2 with the wrong-figure model |
| `src/inspect_traces.py` | reads a project's spans back from Phoenix's REST API (`GET /v1/projects/{project}/spans`) and checks them: one root per trace, no orphan spans, every stage present, a span kind on each span, no content unless it was captured |
| `../tests/test_tracing.py` | 25 offline tests (in-memory exporter, fake local collector) |
| `examples/` | optional Mindora material, not needed by the demo: integration code (`mindora-integration/`), trace-run and analysis scripts (`evaluation/`) and real span trees from the synthetic Mindora run (`traces/`) |

All commands below run from the project root after `scripts\setup.ps1` (see [../docs/INSTALLATION.md](../docs/INSTALLATION.md)).

Run the tests (no Phoenix server needed):

```powershell
.venv\Scripts\python.exe -m pytest
```

Run the demo without tracing:

```powershell
.venv\Scripts\python.exe demo\src\run_demo.py
```

Run it with tracing, metadata only (needs a local Phoenix on 127.0.0.1:6006, started with `scripts\start.ps1`):

```powershell
.venv\Scripts\python.exe demo\src\run_demo.py --trace
.venv\Scripts\python.exe demo\src\inspect_traces.py --project traced-rag-demo
```

Add `--capture-content` to also export text, redacted. The corpus is synthetic. Pass `--expect-content` to the inspector for such a run.

```powershell
.venv\Scripts\python.exe demo\src\run_demo.py --trace --capture-content --project traced-rag-demo-content
.venv\Scripts\python.exe demo\src\inspect_traces.py --project traced-rag-demo-content --expect-content
```

In Phoenix (project `traced-rag-demo`) you will see 7 traces with 8 spans each:
- the two wrong-figure answers end in a `rag.claim_gate` span with `rag.gate.stage=figure-mismatch`;
- the security-officer question is accepted by the gate but fails the expected-fact evaluator. The demo reproduces this "supported but off-question" failure on purpose; Mindora's OR-07 case shows the same mode.
