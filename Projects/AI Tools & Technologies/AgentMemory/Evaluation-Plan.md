# Evaluation plan

**Status: designed, not run. No performance claim is made.**

## Systems
| Id | System |
|---|---|
| 0 | Today's baseline: Claude project memory files and `PROJECT_STATE.md` |
| A | Mindora alone (a test instance, never production) |
| B | AgentMemory alone |
| C | Both, results shown side by side |

System 0 was added to the requested three. Without it, a gain could not be told apart from what plain files already do.

## Data
About 60 synthetic session records over three invented projects: decisions, errors with fixes, test results, 10 corrected decisions, 10 near-identical facts in different projects, and 10 questions with no answer. Questions and expected evidence are written before the first run.

## Measures and pass marks
The marks are proposals for the owner to confirm before the run.

| Measure | How | Pass |
|---|---|---|
| Recall at 5 | Expected evidence in the first 5 results | at least 0.85, and 0.10 above system 0 |
| Precision at 5 | Relevant results in the first 5 | Report |
| Evidence correctness | The result states the expected fact | at least 0.90 |
| Cross-agent recall | Saved in one agent, found in the other | at least 0.90 |
| Isolation | Results from another project | 0 |
| Provenance | Project, time and session all correct | 1.00 |
| Superseded shown as current | Corrected-decision cases | 0 |
| Wrong replacement | Near-identical facts lost | 0 |
| Abstention | No-answer questions without an invented decision | at least 0.95 |
| Duplicates | Repeated facts in the first 5 | at most 0.05 |
| Speed | Median and 95th percentile of 100 queries | 95th percentile under 500 ms |
| Resources | Memory, CPU, GPU memory, idle and busy | No GPU use; under 500 MB |
| Storage growth | Size after 100, 1,000 and 5,000 records | Report |
| Reliability | 20 restarts, 3 of them forced | No acknowledged record lost |

## Method
Three runs per system, same questions, fixed order of results, raw output kept. Checks are rule-based. The local 3B model is not used as a judge, because earlier Ragas and DeepEval work found it unreliable.
