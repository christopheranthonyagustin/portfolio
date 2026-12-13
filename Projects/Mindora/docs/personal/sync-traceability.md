# Continuous sync and Obsidian integration: plan, traceability and acceptance tests

This covers the two added requirements: **Continuous Portfolio Monitoring, Synchronization and Reconciliation** (PS) and **Native Obsidian Vault Integration and Continuous Synchronization** (OB). Decisions are in ADR 0011 and ADR 0012. Every test named here was run, and the results are in `test-report.md`, section 6.

## 1. Implementation plan (as delivered)

| Step | Work | Status |
|---|---|---|
| 1 | Registry fields and schema (migration 2): first/last seen, last extracted/indexed, file created, missing since, path history, knowledge status and review flags | Done |
| 2 | Identity by content: rename, move, folder rename, restore elsewhere; generated notes followed by `mindora_id` | Done |
| 3 | Deletion lifecycle: Missing → retention → Deleted (purge optional), restore, dependent-knowledge evaluation | Done |
| 4 | Chunk-level diff: unchanged chunks keep ids and vectors; only new text is embedded | Done |
| 5 | Watcher (debounced, overflow → reconcile), sync orchestrator, worker and job wiring | Done |
| 6 | Obsidian write safety: compare-and-swap writes, deleted/moved/edited generated notes respected | Done |
| 7 | Link integrity after renames and moves (auto in generated notes, proposals in yours) | Done |
| 8 | Document knowledge notes from PDF/DOCX/XLSX with provenance and duplicate prevention | Done |
| 9 | Health report (`mindora sync-report`), CLI `scan` and `publish-documents` | Done |
| 10 | 17 PS + 12 OB acceptance tests, full suite, docs | Done |

## 2. Architecture

```
 FileSystemWatcher (vault + document roots) ──paths──► debounce ──► job "sync.paths" ─┐
 schedule / start-up / overflow ─────────────────────────────────► job "scan" ───────┤
                                                                                       ▼
                                                                              PortfolioSync (one at a time)
   IngestionPipeline: detect (size+mtime → hash) · relocate by content / mindora_id · restore
                      · extract · dedup · chunk diff · graph (links, tags, aliases) · mark missing
   → follow-ups: LinkIntegrity (after renames/moves) · DocumentPublisher (document notes)
   → retention (Missing → Deleted) · temp cleanup · VectorIndexer (embed new chunks, delete tombstoned vectors)
   → SyncReport (read-only diagnostics)
```

| Component | File |
|---|---|
| Registry and history | `Infrastructure/Data/Migrations.cs` (migration 2), `Data/StoreSync.cs`, `Data/Store.cs` |
| Detection, identity, lifecycle | `Infrastructure/Ingestion/IngestionPipeline.cs` |
| Orchestration | `Infrastructure/Sync/PortfolioSync.cs` |
| Watcher | `Infrastructure/Sync/PortfolioWatcher.cs`, wired in `App/Worker.cs` and `App/Services.cs` (JobProcessor) |
| Health report | `Infrastructure/Sync/SyncReport.cs`, CLI `sync-report` |
| Link integrity | `Infrastructure/Publishing/LinkIntegrity.cs` |
| Generated-note rules | `Infrastructure/Publishing/GeneratedNotes.cs`, `VaultWriter.cs` (compare-and-swap) |
| Document knowledge | `Infrastructure/Publishing/DocumentPublisher.cs` |
| Settings | `Core/Options/MindoraOptions.cs`: `Sync.*`, `Vault.DocumentExtensions`, `Vault.MaxDocumentBytes`, `Publishing.PublishDocuments`, `Publishing.MinDocumentChars` |

## 3. Traceability: requirement → design → test

### Portfolio monitoring and reconciliation

| Requirement | How it is met | Test |
|---|---|---|
| Detect new files and nested folders | Watcher (subfolders) + reconciliation walk | PS-01, PS-02, OB-06 |
| Detect modified and replaced documents; fingerprinting | size+mtime, then SHA-256, then content fingerprint; versions kept | PS-03, PS-04, OB-05 |
| Detect renamed, moved, folder-renamed files; keep identity; no reprocessing | relocation by content hash, `source_paths` history | PS-05, PS-06, PS-07, OB-06 |
| Detect deletions; mark missing; invalidate index | Missing status, chunks + FTS removed, vectors tombstoned | PS-08, OB-06 |
| Restore after deletion | same identity restored, or relocated "restored at a new location" | PS-09, OB-11 |
| Update Obsidian links and provenance after a move | LinkIntegrity; chunk provenance rewritten; document notes re-published | PS-10, OB-08, OB-12 |
| Reprocess only affected content; never re-embed unchanged content | chunk diff by content hash; embedding cache | PS-11 |
| Recover after downtime | start-up reconciliation via the job queue | PS-12, OB-11 |
| Watcher overflow recovery | overflow/error → full reconciliation job | PS-13 |
| Clean stale vectors and lexical entries | tombstones, FTS row removal, no chunk-id reuse while a deletion is pending | PS-14 |
| Idempotent; no duplicate artifacts | unchanged → no work; dedupe keys on jobs and knowledge | PS-15, OB-09 |
| Duplicate prevention under concurrent/repeated events | path set de-duplication, one sync at a time, exact-copy linking | PS-16 |
| Preserve historical knowledge; flag knowledge that lost its only source; never auto-delete notes; retention | artifact status `source-missing` / `source-deleted`, flags, retention | PS-17 |
| Registry: id, path, size, times, hash, status, last scan/extract/index, version history | migration 2 columns, `source_versions`, `source_paths` | PS-02, PS-05 |
| Health report | `mindora sync-report` (missing, unindexed, stale embeddings, duplicates, orphans, broken links/embeds, outdated notes, invalid frontmatter, failed files, unsynced disk changes, watcher state, disk/temp) | used in PS-08, OB-08, OB-09 and every consistency check |
| Performance: batching, intervals, disk guard, temp retention, exclusions | `Sync.MaxFilesPerPass`, `ScanIntervalSeconds`, `MinFreeDiskMb`, `TempRetentionHours`, exclusions | PS-15 (no work when unchanged); covered by configuration |

### Obsidian integration

| Requirement | How it is met | Test |
|---|---|---|
| Discovery; respect conventions; do not reorganize | scanner with exclusions (`.obsidian`, `.trash`, proposals); conventions learned read-only | OB-01 |
| Indexing (text, links, tags, aliases, backlinks) | parser → chunks, `links`, `tags`, `aliases` (generated notes too) | OB-02 |
| Preserve frontmatter, tags, aliases | changes are text-minimal; revisions saved | OB-03 |
| Preserve wikilinks and embeds | same | OB-04 (with OB-03) |
| Detect manual edits | watcher + reconciliation; edited generated notes get proposals | OB-05 |
| Detect create, rename, move, delete | relocation and missing lifecycle | OB-06 |
| Safe updates; never overwrite concurrent edits | compare-and-swap write; stale approvals refused | OB-07 |
| Link integrity after a move | LinkIntegrity + proposals; broken-link report | OB-08 |
| Duplicate prevention | "covered by your note", one note per document/conversation, duplicate generated notes reported | OB-09 |
| Markdown, SQLite, FTS and vectors in sync | consistency assertions after a session of changes | OB-10 |
| Offline recovery | reconciliation; deleted generated notes not recreated; restore resumes | OB-11 |
| Publish RAG-derived document knowledge with provenance and links | DocumentPublisher | OB-12 |

## 4. Acceptance tests

Files: `tests/Mindora.Tests/Integration/PortfolioSyncTests.cs` (PS-01 to PS-17), `ObsidianSyncTests.cs` (OB-01 to OB-12; OB-03 and OB-04 are one test), `SyncTestKit.cs` (helpers).

Each test uses a real temporary vault on disk, the real SQLite and FTS5 store, the real pipeline, extractors and writers, and the in-memory vector store with the deterministic fake embedder. Most tests end with a consistency check. It requires that SQLite chunks, FTS rows and vector points are the same set, that there are no pending tombstones or orphaned entries, and that nothing on disk is unsynchronized according to the sync report. PS-01 also runs the real `FileSystemWatcher`.
