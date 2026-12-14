# Limitations

## Demo
- The pipeline is deterministic and extractive: no model, no embeddings, five invented documents. It shows the tracing approach, not retrieval quality.
- Token counts on `rag.generate` are word counts, not tokenizer counts.
- The expected-fact evaluator is a set of regexes for the five demo questions only.
- Verified on Windows only. The scripts are PowerShell; the Python code itself is not Windows-specific.
- The Phoenix server environment is a 149-package lock taken from the Mindora investigation (it includes analysis packages such as `arize-phoenix-client` and `arize-phoenix-evals`). It is larger than the server alone needs.

## Mindora integration (from the original assessment, section 12)
- No spans for the dense availability probe, SQLite query logging after the answer, MCP tool calls, the HTTP receiver or worker jobs.
- Route, lexical, fusion and rerank spans are created afterwards from measured durations: lengths are accurate, start times and order are approximate.
- ClaimGate spans record claim statuses from before superseding-source resolution (OR-04 shows `Contradicted` for a kept claim).
- Up to 10 retrieval documents and 12 claims are recorded per span.
- Content capture is all or nothing.
- The Orion corpus has 7 chunks and dense retrieval was off, so retrieval and ranking failures could not be observed.
- Phoenix's own LLM evaluators were not used; the only local judge (llama3.2:3b) was not reliable enough in the Ragas and DeepEval work.
- Older builds were compared by replaying recorded answers, not their spans.

## Portfolio copy
- `demo/examples/evaluation/` and `demo/examples/mindora-integration/` are reference copies. They need the Mindora repository, a Mindora build and its Phoenix project; they were not re-run during the recovery.
- The reports in `reports/` are the original investigation documents. Paths inside them refer to the Mindora folder layout (`observability/phoenix/...`) and to the portfolio layout at the time (`demo/tests`, `examples/...`).
- No open-source license has been chosen for the author's own code (see [../LICENSE](../LICENSE)).
