# Examples (all synthetic)

| Path | What | Produced by |
|---|---|---|
| `prompts/orion-answer.json` | the managed answer prompt; seeded into Langfuse as version 1, label `production`, if none exists | hand-written |
| `evaluation/orion-demo-dataset.json` | 5 questions about the fictional Orion project with required facts (regex) and expected behaviour | hand-written |
| `evaluation/experiment-result.json` | both experiment variants, per-item answers and scores, and what was read back from Langfuse | `scripts\test.ps1 -Live -SaveExamples` (clean copy, 2026-12-14) |
| `synthetic_traces/demo-run.json` | 7 traces as Langfuse stored them (observations with types, parents, timings, usage, prompt link, redacted content) | same run, via the v2 Observations API |

Trace and dataset ids in these files belong to a disposable local instance that has since been removed.
