# Proof of concept: completion report

2026-12-20 · AgentMemory 0.9.38 · synthetic data only

> **Superseded on 2026-12-21:** the reviewed-notes experiment ended with REJECT. See [Reviewed notes](Reviewed-Notes-Results.md).

## Recommendation: CONTINUE RESEARCH
AgentMemory stores and finds coding memories reliably when the question uses the same words. It is **not safe for real sessions, and not trustworthy enough as a record of current decisions**. It is not ready for a security review, because known weaknesses are still open.

**Why not REJECT:** direct recall, debugging history, isolation with a project name, and crash survival all worked. The storage and deletion leaks could be closed in a small patch.

**Why not APPROVE FURTHER POC:** more testing of the same version would not change the main problems:
1. Redaction depends on recognising secrets. Even the improved copy missed 21 of 34 cases written to defeat it.
2. A correction by the other agent leaves the old decision current. In two of three cases the old one ranked first.
3. It cannot signal that nothing relevant was found.
4. A different fact in similar words can make a memory disappear from search.

## Completion criteria
| Criterion | Result |
|---|---|
| 1. Runs independently | Met |
| 2. Original failure reproduced and explained | Met: 7 of 16 redacted, 9 stored |
| 3. Expanded security tests | Met: 85 credentials, 6 personal, 44 ordinary lines, 34 hostile cases |
| 4. Baseline and improved results documented | Met |
| 5. Retrieval scenarios tested | Met; reworded questions, corrections and missing evidence did poorly |
| 6. Project isolation verified | Holds only when the project is given |
| 7. Deletion and provenance evaluated | Met: baseline deletion is incomplete, and the session link is missing |
| 8. Mindora compatibility documented | Met |
| 9. No production change | Met, see below |

## Production check
- Nothing in the tests contacted Mindora, its database, Qdrant, Ollama, n8n or FreeLLMAPI. Mindora's health page was read before the work and after the main tests, and reported healthy.
- No hooks were installed. `.claude/settings.json` and `.codex/config.toml` have the same checksums as before.
- This folder is inside the vault Mindora watches, as requested. Mindora therefore indexes these documents like any other note. Programs, databases and test data are in a folder it skips or in file types it does not read.
- The engine created `C:\Users\chris\.iii` in the real user folder. It held only its own status files and was removed after the tests.

## Files
| Path | Content |
|---|---|
| `poc/scripts` | Install, start and stop, and the patch that builds the improved copy |
| `poc/lib` | Test cases, synthetic memories, improved redactor, local embedding stand-in |
| `poc/tests` | All tests |
| `poc/results` | Raw results |
| `poc/.cache` | Programs and test databases, not in git. Can be deleted |

## If the research continues
1. Watch upstream for wider redaction and complete deletion. The main branch has started on both.
2. Test a "reviewed notes only" mode: no session capture, short notes approved by a person.
3. Compare that with what exists today: Claude Code's memory files and `PROJECT_STATE.md`. AgentMemory must beat them to be worth running.

Each of these needs separate approval.
