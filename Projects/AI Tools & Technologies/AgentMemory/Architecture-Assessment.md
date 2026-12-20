# Architecture assessment

## Confirmed by the proof of concept (2026-12-20)
| Phase 1 finding | Test result on 0.9.38 |
|---|---|
| Runs as an independent local service | Confirmed, on 127.0.0.1 only |
| Own file store, separate from SQLite and Qdrant | Confirmed |
| Project filter is not an access boundary | Confirmed: 0 foreign results with a project, 29 without |
| Replacement when word overlap is above 0.7 | Confirmed, but **only between memories of the same agent** |
| Old versions leave search but stay stored | Confirmed, and they also survive deletion |
| Session link stored with memories | **Not confirmed:** empty for all 17 memories saved directly |
| A broader redaction rule for imports | **Not in the published package**, only in the main branch |
| Ollama with `bge-m3` | Still not tested |

A setup for tests needs its own user folder, data folder and ports. `poc/scripts/server.mjs` does this. The engine still writes status files to the real user folder.

The rest of this page is the Phase 1 text.

Based on the source at commit `67424cb` (2026-12-20). File names refer to that repository.

## Components
| Part | What it is |
|---|---|
| Worker | TypeScript on Node.js 20 or newer. Holds the memory logic |
| Engine | `iii` 0.25.1, a separate Rust program. The CLI downloads it and checks its SHA-256 |
| Storage | The engine's file store, or Redis. **Not SQLite and not Qdrant** |
| Search | Its own BM25 index, plus an optional vector index in the worker, plus an optional graph |
| Interfaces | REST on 3111, web viewer on 3113, engine socket on 49134, MCP (54 tools defined) |
| Capture | Hook scripts run by the coding agent; they post to the REST interface |

The generated configuration binds the engine and REST listener to `127.0.0.1`.

## Retrieval
- Keyword search works with no model.
- Embeddings are off until chosen. The `local` option downloads `Xenova/all-MiniLM-L6-v2` (384 dimensions) and runs through Transformers.js.
- An OpenAI-compatible address, model and dimension can be set. Ollama with `bge-m3` is therefore plausible, but **not tested**.
- LLM summaries are off until a provider is chosen.

## Capture
| Agent | Hook events |
|---|---|
| Claude Code | 12: session start and end, prompt, before and after tools, tool failure, compaction, subagents, task completed, notification, stop |
| Codex | 6: session start, prompt, before and after tools, compaction, stop |

Tool output is stored up to 8,000 characters. A session keeps 500 observations by default and then drops the least important.

## The proposed flow, step by step
| Question | Finding |
|---|---|
| Independent service? | Yes |
| Local REST or MCP? | Both |
| Can sessions be captured? | Yes, by hooks in both agents. Not tested here |
| Project isolation? | A search filter, not an access boundary; see below |
| Can Mindora query it? | Yes over REST, through a new adapter |
| Combined retrieval? | Feasible, but the two scores are not comparable. Merge by rank, or show two sections |
| Provenance and time? | Session, project, channel, capture time and source observation ids are stored |
| Duplicates? | Capture: event ids, or a 5-minute in-memory window. Memories: word overlap |
| Corrected decisions? | A new memory replaces an old one when word overlap is above 0.7. The old one is kept but leaves search |

## Two weaknesses confirmed for our setup
**Project names.** `_project.ts` uses the name of the git repository:

| Folder | Project name it would get |
|---|---|
| Mindora, CareerOps, AI-Assistant | `portfolio` (all three) |
| Jarvis Home | `Jarvis Home` |

`AGENTMEMORY_PROJECT_NAME` overrides this, but has to be set correctly for every session.

**Supersession by word overlap.** We ran its own function on four pairs:

| Pair | Overlap | Result |
|---|---|---|
| "Use Qdrant…" / "Do not use Qdrant…" | 0.89 | Replaced, correct |
| Port 47821 / port 47900 | 0.78 | Replaced, correct |
| Redis chosen / moved to SQLite, worded differently | 0.21 | **Both stay current** |
| Project Alpha backup / Project Beta backup | 0.75 | **Wrongly replaced** |

A memory saved without a project is also compared with memories of every project.

## Responsibilities
The proposed split is achievable: AgentMemory for session history, Mindora for the vault and personal knowledge. Duplication appears only if sessions are also copied into the vault. The rule should be that a session stays in AgentMemory, and only a validated conclusion becomes a note.

## Maintenance
First commit in February 2026, still before version 1.0, about 31,000 stars, 299 open issues and pull requests, and very active: the latest merge was on the day of this review. The project's benchmark claims were not checked.
