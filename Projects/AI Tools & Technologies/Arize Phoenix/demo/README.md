# Independent demo: a traced RAG pipeline

This is a deterministic RAG pipeline over five invented documents. It has no model, database or network dependency. Its stages are route, retrieve, rerank, context, generate, claim gate and respond. It is traced exactly like Mindora, with OpenTelemetry spans and OpenInference attributes, and exports to a local Arize Phoenix only when asked.

| File | Purpose |
|---|---|
| `traced_rag/pipeline.py` | the pipeline and its spans; the generator is injectable, so a "wrong-figure model" can be simulated |
| `traced_rag/tracing.py` | opt-in OTLP/HTTP setup: loopback check, batch processor, bounded shutdown |
| `traced_rag/redaction.py` | redaction applied to every exported text attribute |
| `traced_rag/evaluation.py` | deterministic expected-fact evaluator (no LLM judge) |
| `run_demo.py` | runs 5 questions, plus 2 with the wrong-figure model |
| `tests/test_tracing.py` | 25 offline tests (in-memory exporter, fake local collector) |

Install the packages and run the tests (no Phoenix server needed):

```powershell
python -m venv .venv
.venv\Scripts\python.exe -m pip install -r requirements.txt
.venv\Scripts\python.exe -m pytest
```

Run the demo without tracing:

```powershell
.venv\Scripts\python.exe run_demo.py
```

Run it with tracing, metadata only (needs a local Phoenix on 127.0.0.1:6006):

```powershell
.venv\Scripts\python.exe run_demo.py --trace
```

Add `--capture-content` to also export text, redacted. The corpus is synthetic.

```powershell
.venv\Scripts\python.exe run_demo.py --trace --capture-content
```

In Phoenix (project `traced-rag-demo`) you will see 7 traces with 8 spans each:
- the two wrong-figure answers end in a `rag.claim_gate` span with `rag.gate.stage=figure-mismatch`;
- the security-officer question is accepted by the gate but fails the expected-fact evaluator. The demo reproduces this "supported but off-question" failure on purpose; Mindora's OR-07 case shows the same mode.
