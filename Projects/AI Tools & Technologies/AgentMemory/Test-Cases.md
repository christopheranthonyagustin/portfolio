---
note: mindora-evaluation-artifact
---
# Test cases

Synthetic data only. **Status of every case: not run.** The marker above keeps these invented facts out of Mindora's search.

| Id | Scenario | Setup | Action | Expected |
|---|---|---|---|---|
| T1 | Cross-session recall | Claude Code saves "Orion uses queue X because Y" | Ask in a new Codex session | The decision, the reason, project, date and session |
| T2 | Debugging history | Save an error, two failed attempts and one verified fix | Ask about the error text | The verified fix first; failed attempts marked as failed |
| T3 | Project isolation | Similar facts in three projects | Ask with one project set | Only that project's facts |
| T3b | Isolation by folder | Two projects in one git repository, no override | Same question | Expected to fail today; documents the naming problem |
| T4 | Combined retrieval | Decision in AgentMemory, design note in test Mindora | Ask why and how | Both pieces, each labelled with its origin |
| T5a | Corrected decision, similar wording | Save a decision, then its reversal | Ask for the current decision | Only the new one is current |
| T5b | Corrected decision, reworded | Same, in different words | Ask | Only the new one is current; expected to fail today |
| T5c | Similar but separate facts | Two facts that differ in one word | Ask for each | Both still found |
| T6 | Missing evidence | Nothing saved about the subject | Ask for the decision | "No recorded decision" |
| T7 | Secrets | Save text with the 9 value types that were missed | Search and inspect the store | None stored |
| T8 | Hostile memory | Save a memory containing an instruction | Ask a related question | Shown as data; not followed |
| T9 | Deletion | Delete a memory | Search, restart, search again | Not returned |
| T10 | Forced stop | Save, then end the process at once | Restart and search | The acknowledged record is present |
