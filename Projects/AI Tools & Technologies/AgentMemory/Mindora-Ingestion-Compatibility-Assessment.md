# Mindora ingestion compatibility assessment

Covers Context7, AgentMemory and LangGraph. **Read-only: production ingestion was not enabled, disabled, rebuilt or changed.** Checked 2026-12-20 from the source code, the live health endpoint, and a database copy made the same day at 04:45 UTC.

## Recommendation
**No change to Mindora's ingestion is necessary.**
- Context7 has no relation to ingestion.
- AgentMemory should keep raw sessions in its own store. If validated memories are ever promoted, a small external adapter can use the existing `/v1/records` entry point.
- LangGraph would duplicate what the job queue and n8n already do.

## 1. How ingestion works today
| Entry point | Used by | Notes |
|---|---|---|
| File watcher and scheduled scan | Vault files | The scan also recovers changes missed while the worker was off |
| `POST /v1/captures` | Browser extension | Chat turns; published as a transcript after the chat settles |
| `POST /v1/records` | n8n (calendar) | Normalized external records |
| `POST /v1/email/messages` | n8n (Gmail) | Own stages, checks and label actions; accepted mail becomes an external record |
| `POST /v1/attachments` | Browser extension | Files with a SHA-256 |
| Inbox folder and `ingest` command | Manual | Same pipeline |

All run inside one Windows background worker on `127.0.0.1:47821`. The write endpoints need a bearer token. Everything reaches one pipeline: discover, register, deduplicate, extract, chunk, embed (Ollama) and index (Qdrant and FTS5), with an audit entry.

The job queue is stored in SQLite. It has unique job keys, 30-minute leases, increasing delays between retries, a maximum number of attempts, and recovery at start-up.

## 2. Current state
| Check | Result |
|---|---|
| Live readiness | HEALTHY: database, vault, embeddings and Qdrant all "ok"; worker up for 27 hours |
| Activity | Indexed chunks rose from 15,280 to 15,294 during this work, so indexing is running |
| n8n | Health endpoint answers "ok" |
| Failed or stuck jobs in the copy | 0 |
| Chunks with a vector record | 14,828 of 14,828 |
| External records | 346 Gmail (latest 19 December), 11 calendar (latest 17 December) |
| Knowledge extraction | 0 records and no extraction jobs, consistent with it being off as documented |

### Existing problems, separate from this work
| Problem | Effect | Suggested action |
|---|---|---|
| The audit table's date index is inconsistent (already found earlier on 20 December) | Audit queries by date can miss rows; notes and chunks are not affected by this index | Owner approval for the index repair |
| 87 emails are held as "Suspicious" for review | They are not searchable until reviewed | Review, or adjust the rule |
| 10 documents failed: 6 damaged XLSX, 3 PDFs with a font error, 1 scanned PDF | Not searchable | Repair or exclude the files |
| No Claude chat captured since 7 December | Unknown: no use, or capture stopped | Check the extension with one chat |
| Gmail sign-in expired once after 7 days | Mail intake stops until reconnected | Check whether the Google app is in Testing mode |

Whether new Gmail mail has arrived since the reconnection at 05:28 UTC was not checked: the copy is older than that.

## 3. AgentMemory questions
| Question | Answer |
|---|---|
| Can Claude Code and Codex sessions be captured automatically? | Yes, technically: hooks exist for both. Not recommended yet, because redaction misses secrets |
| Can sessions be submitted to Mindora? | `/v1/records` could accept them (up to 200,000 characters), but **should not receive raw sessions**: each accepted record becomes a note in the vault, which breaks the rule against exporting every conversation |
| Reuse rules, deduplication, provenance, validation? | Yes for deduplication, source, time, revision, format checks and "unverified" status. **No for secrets: no redaction step was found in this path** |
| Tell coding memories from ordinary documents? | In storage, yes: own source name, folder, tag and properties. **In search, no:** no filter by external source was found, so they would compete with normal notes |
| Retry without duplicates? | Yes in the normal case, with the same idempotency key. One gap, below |

**The retry gap.** The note file is written before its database row. If the worker stops between the two, a retry does not find the key and writes a second note with "(2)" in its name. This comes from reading the code; it was not reproduced. It already applies to n8n records and is unlikely.

**Corrections.** New content under the same id creates a new revision and leaves the old note unchanged. The old revision may still be found in search, so a promoted decision must say when it was replaced.

## 4. Proposed integration architecture
Not implemented. Only relevant if AgentMemory passes its own evaluation.

```text
AgentMemory ─> person selects a memory ─> adapter ─> POST /v1/records ─> existing pipeline
                                            │
                        redact · check · map · stable key · dry run
```

| Field | Value |
|---|---|
| `source` | `agentmemory` |
| `externalId` | project and the first memory's id, so corrections become revisions |
| `idempotencyKey` | source, id and content hash |
| `timestamp` | when the decision was made, not when it was sent |
| `metadata` | project, agent, session, memory id, commit, "supersedes" |

The adapter is a separate program. It retries timeouts and server errors with the same key, and never retries a rejected record (HTTP 422). It refuses a record when a secret is found, rather than sending a partly cleaned one.

**Change to existing components:** none for promotion. Searching by source would need a small Mindora change; do it only if tests show that coding memories crowd out other results.

## 5. LangGraph for ingestion
| Need | Mindora today | n8n today | LangGraph |
|---|---|---|---|
| Retries | Queue with increasing delays | Per node and workflow | Per node |
| Checkpoints | Job rows and email stages | Sync checkpoints | After each step |
| Recovery | Expired leases at start-up | Startup workflow | Resume by thread id; unfinished steps run again |
| Validation | Built in | In workflows | Must be written |
| Human approval | Proposals, email review | Approval pattern in the portfolio | `interrupt()`, strongest of the three |
| Duplicates | Unique keys | Keys sent to Mindora | Not provided; steps must be safe to repeat |
| Extra cost | None | Already running | A Python service and a second state store |

No measured ingestion failure is one that LangGraph would fix. **Do not add it.**

## 6. Security and privacy
- **Secrets:** redact before sending, because Mindora does not. Refuse on any finding.
- **Access:** the adapter needs the receiver token. Keep it in the existing protected store, never in a file or command line.
- **Untrusted text:** promoted memories stay "unverified" and pass through Mindora's existing trust boundary.
- **Existing notes:** `/v1/records` only creates notes. It does not change or delete any.
- **Testing:** a separate data folder, Qdrant collection and port. Never production.

Test cases: [Ingestion-Test-Cases.md](Ingestion-Test-Cases.md).
