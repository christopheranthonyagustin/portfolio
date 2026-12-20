# Mindora integration plan

**Documentation only. Nothing here is implemented or approved.** Mindora was not read, called or changed for this plan. It uses the Phase 1 review and the test results.

## After the reviewed-notes experiment (2026-12-21)
Nothing here should be built. The experiment found no value that Mindora does not already cover: reviewed `PROJECT_STATE.md` files with meaning-based search matched reviewed notes on every question, and Mindora already indexes those files with its own vector search. Mindora was not used in the test, so how well its search does on this dataset is **not tested**. If agent decisions need more structure later, the smaller step is inside Mindora's own process: keep decisions in the state files (reviewed through Git), with a status per line and the commit as provenance. See [Reviewed notes](Reviewed-Notes-Results.md).

## Roles
| Mindora | AgentMemory |
|---|---|
| Personal knowledge, vault, portfolio, general search, existing ingestion, SQLite FTS5 and Qdrant | Coding decisions, debugging history, attempts, verified resolutions, development workflows |

```text
Claude Code / Codex ──> AgentMemory ──> Memory Retrieval Adapter ──> Mindora Query Router
                             │
                             └── person approves one memory ──> Mindora records endpoint ──> new note
```

## Assessment
| Topic | Evidence | What an adapter must do |
|---|---|---|
| REST | Tested. Search, save, forget and export worked over HTTP with a key | Use REST with a short timeout |
| MCP | Exists, not tested. Hidden from Codex by the current gateway | Do not depend on it |
| Project identity | Names are free text and case-sensitive. The default name would be `portfolio` for three projects | Keep one fixed list of project names |
| Isolation | Clean only when the project is given | Refuse any request without a project. Use a separate store for sensitive projects |
| Content | Search returns an 80-character title, not the text | Fetch the full text by id in a second call, with the project |
| Provenance | Agent, project, time and file are kept; the session is not | Put the session reference in the text or file field |
| Relevance | The top score is always 1.0 | Apply its own relevance check, and say "nothing found" |
| Superseded decisions | Not reliable between agents | Correct with the `evolve` call; show dates; never present two current decisions as one |
| Duplicates | Same text merges; reworded text does not | Compare before export |
| Secrets | Redaction is not dependable | Check again in the adapter, and let a person approve |
| Selective export to the vault | Nothing automatic | One approved memory creates one new note and never overwrites |
| Ingestion | Phase 1 found that the existing records endpoint can take a new note | No change to the ingestion pipeline |
| Failure recovery | Confirmed memories survived two forced kills | If it is down, Mindora answers as it does today |

## Order, if ever approved
1. Let an agent query both systems and show two separate lists. No change to Mindora.
2. Add a read-only adapter, off by default, only if step 1 shows a measured gain.
3. Add export of single approved memories.

Each step needs its own approval and a security review. Today the results do not support step 1 with real data.
