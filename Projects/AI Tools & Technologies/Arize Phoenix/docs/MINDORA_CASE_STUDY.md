# Case study: tracing Mindora with Phoenix

**Mindora** is a local RAG system over a personal Obsidian vault. It is written in .NET 10 and uses:
- SQLite FTS5 for lexical search and Qdrant for dense search;
- reciprocal rank fusion and a reranker;
- Ollama llama3.2:3b for generation;
- a deterministic **ClaimGate**, which checks every claim of a draft against the retrieved passages before an answer counts as grounded.

## Question
Earlier Ragas and DeepEval runs showed which benchmark answers were wrong. They could not show where in the pipeline each answer went wrong, or what each stage cost. This project asked whether Phoenix could do that, and whether it should stay in the toolchain.

## Setup
- **Instrumentation:** 11 stages, as described in [ARCHITECTURE.md](ARCHITECTURE.md). It is off by default, exports only to loopback, records metadata by default and redacts content.
- **Data:** the synthetic "Orion" benchmark (9 questions, 7 invented notes) on a hash-checked disposable copy. Vector search was off by design.
- **Runs:** 3 repeats with tracing and content capture on, then 3 repeats with tracing off as a baseline.

## Results
| | |
|---|---|
| Traces / spans | 27 / 363 (about 13 spans per question) |
| Required facts | 27/27 traced, 27/27 untraced |
| Behaviour change from tracing | none (the only differences were model wording, which also varied within the untraced run) |
| Overhead | within noise (115.3 s traced vs 117.2 s untraced for 27 CLI queries) |
| Build comparison (replay experiments) | 1.6.1: 6/9, remediation RC: 8/9, final RC: 9/9 |

## Findings Phoenix made visible
1. **An untraced 2.1 s in retrieval.** The retrieve span took about 2.17 s, but its children add up to about 85 ms. The gap is the vector-store availability probe hitting a stopped Qdrant.
2. **How OR-02 was saved.** Draft 1 was rejected with `claim-contradicted` ("the source denies 'personal devices'"). The source-statements gate accepted 3 supported claims. One LLM call in total.
3. **The cost of an unanswerable question (OR-07).** Answerability reported "sufficient, coverage 1.0", but no passage names the security officer. Three ClaimGate rejections and 2 LLM calls (1,422 prompt tokens, 5.5 s) came before a correct abstention.
4. **An instrumentation fidelity gap (OR-04).** A claim resolved by a later source still shows `Contradicted`, because the gate returns the verifier's statuses from before resolution. Mindora's own diagnostics have the same gap.
5. **Disclosure noise.** The unrelated API v1/v2 disagreement is appended to every answer.
6. **A self-referential conflict (OR-02).** "Another passage states otherwise" is reported when that passage is the claim's own chunk.

## Verdict
Keep Phoenix as an optional, local, development-time diagnostic tool, off in production. It complements Ragas and DeepEval:
- the scores say whether an answer is good;
- the traces say why it came out that way, without needing an unreliable small LLM judge.

Recommendations were documented, not implemented. See [PHOENIX_MINDORA_ASSESSMENT.md](../reports/PHOENIX_MINDORA_ASSESSMENT.md), section 14.
