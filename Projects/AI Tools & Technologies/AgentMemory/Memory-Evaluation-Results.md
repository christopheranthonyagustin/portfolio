# Memory evaluation results

17 synthetic memories in four invented projects (Mindora, Jarvis Home, AI Assistant, CareerOps). Search was keyword only: no embedding model was downloaded, and Mindora's Ollama was not used. **Baseline and improved copies gave the same results**, so each number applies to both. Raw data: `poc/results/memory-*.json`.

## Retrieval, 19 questions
| Kind | Questions | Right answer first | Found in top 5 | Precision |
|---|---|---|---|---|
| Direct | 8 | 8 | 100% | 53% |
| Debugging history | 4 | 4 | 100% | 25% |
| Combined: memory and document | 2 | 2 | 100% | 50% |
| **Different wording** | 5 | **1** | **20%** | 50% |
| All | 19 | 15 | 81% | 42% |

Precision is the share of returned results that were wanted.

## Scenarios
| Scenario | Result |
|---|---|
| Cross-session recall, one agent writes and the other asks | 13 of 17 first. The 4 misses are the reworded questions |
| Debugging history | Passed: the verified resolution came first, 4 of 4 |
| Project isolation, project given | Passed: 0 foreign results in 19 questions, and 0 when asking by id |
| Project isolation, project **not** given | **Failed:** 29 foreign results. Any caller with the key can do this |
| Memory without a project | Not shown inside a project |
| Combined retrieval | Passed, 2 of 2, with the document stored as a memory |
| Superseded decisions | **Mostly failed**, see below |
| Missing evidence | **Failed:** 5 of 10 returned nothing, the other 5 returned unrelated memories |
| Provenance | Project, agent, text, file and time correct, 17 of 17. No link to the session, 0 of 17 |
| Duplicates | Same text twice: one current copy. Reworded: two copies. Repeated event: dropped |

## Superseded decisions
| Case | Old decision still returned? |
|---|---|
| Same wording, new port, **same agent** | No, replaced |
| Same wording, new port, **other agent** | **Yes, and ranked above the correction** |
| Reworded reversal, other agent | Yes, below the correction |
| Short reversal, other agent | **Yes, above the correction** |
| Explicit correction with the `evolve` call | No |
| Two **different** facts in similar words (Alpha and Beta backup) | The Alpha fact was **wrongly replaced** and no longer found |

Automatic replacement only compares memories saved by the same agent. If Claude Code decides and Codex corrects, both stay current.

## Missing evidence
The best result always scores 1.0, whether or not it answers the question. A caller cannot use the score to decide that nothing was found. AgentMemory returns evidence and not sentences, so it does not invent answers itself, but the agent reading the results could.

## Limits
Small sample, invented text, one author. The agents were simulated by their names: no real Claude Code or Codex session was used. Embeddings may improve the reworded questions, which was not measured.

## Reproduce
    node tests/memory.mjs baseline
    node tests/memory.mjs improved
