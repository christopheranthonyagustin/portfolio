# Mindora Personal: architecture

Mindora Personal is a local, headless knowledge system for one Windows user. It reads the Obsidian vault, documents, media and captured AI conversations. It deduplicates and indexes them, answers questions with citations, and writes generated knowledge back to the vault under a publishing policy. The 0.x documentation baseline in `docs/` is kept unchanged. This file describes what was built.

## Processes

```
 Browser (Chrome/Edge/Brave/Firefox)
   └─ Mindora Capture extension ──HTTPS pages: visible DOM only
         content script → background worker (durable queue)
                              │  POST /v1/captures, Bearer token, loopback only
                              ▼
 mindora.exe run  (Task Scheduler logon task, hidden, per user)
   ├─ Receiver (Kestrel 127.0.0.1:47821)
   ├─ Worker: file watcher · reconciliation (start-up, periodic, after overflow) · job queue · media inbox · conversation settle/publish
   ├─ SQLite  %LOCALAPPDATA%\Mindora\mindora.db  (registry, FTS5, graph, queue, audit)
   ├─ Qdrant  127.0.0.1:6333  (vectors; started as a child process when ExecutablePath is set)
   ├─ Ollama  127.0.0.1:11434 (bge-m3 embeddings; optional chat model)
   └─ Tools   ffmpeg, whisper-cli (child processes), Windows OCR (in-process WinRT)

 mindora.exe <command>  (CLI: status, scan, query, proposals, approve, backup, restore, ...)
```

All network listeners are on loopback. Nothing is sent off the machine.

## Code layout

| Project | Contents |
|---|---|
| `src/Mindora.Core` | Options, domain model, fingerprints/shingles/SimHash, structural chunker, Obsidian parser, dedup engine, query router, RRF fusion and reranking, bounded agentic loop and grounding check, publishing policy, note builder, conversation schema/validation/classifier. No I/O. |
| `src/Mindora.Infrastructure` | SQLite migrations and repository (`Store`), extractors (Markdown, text, PDF, DOCX, XLSX, HTML, image OCR, audio and video via whisper.cpp/ffmpeg), vault paths and scanner, ingestion pipeline, Ollama and Qdrant clients, vector indexer, hybrid retriever, vault writer (atomic writes, proposals, revisions), note refiner, capture service and conversation publisher, DPAPI secrets, backup/restore, file logger. |
| `src/Mindora.App` | Composition (DI and config layering), CLI, worker host, receiver, health, Qdrant supervisor, media inbox, job processor. |
| `tests/Mindora.Tests` | Unit tests and integration tests against real SQLite, real files, a real HTTP pipeline (TestServer), and the real bge-m3, Qdrant, whisper, ffmpeg and OCR (skippable when absent). |
| `extension/` | TypeScript MV3 extension, adapters, queue, options page, vitest tests, real-browser e2e script. |
| `scripts/` | install, uninstall, start, stop, restart, backup, restore, extension e2e. |

## Data flow

1. **Discover.** The scanner walks the vault and configured document roots. It skips `.git`, `.obsidian`, build and dependency folders, reparse points, Mindora's own source folders and the proposals folder.
2. **Extract.** A format-specific extractor runs and keeps provenance (page, sheet, section, timestamp). A failed extraction is recorded as Failed or Unsupported with the reason. It is never stored as empty knowledge.
3. **Deduplicate.** See ADR 0008.
   - Skip, Link and Update are recorded in `dedup_decisions` with a reason.
   - Merge proposals and conflicts are annotations, and conflicts mark the source Disputed.
4. **Chunk.** Chunks are split on heading paths. Code fences are kept whole, and small sections are merged into their parent. Chunks and FTS5 rows are written in one transaction.
5. **Index.** The vector indexer embeds pending chunks with bge-m3, reusing the embedding cache by content hash. It upserts the vectors to Qdrant (collection `mindora_chunks_bge-m3`), removes tombstoned vectors, and raises semantic-duplicate proposals.
6. **Retrieve.** The router picks one of NoRetrieval, DirectLookup, Hybrid (BM25 + dense with RRF k=60 and rerank), Graph (one-hop links, tags and aliases) or Agentic.
   - The agentic mode is bounded by iterations, retrieval calls, LLM calls and time. It decomposes the question, reformulates it, finds conflicts and validates grounding.
   - An answer without enough evidence says so. Citations point to the source, page or section, and version.
7. **Publish.** Conversations settle for 10 minutes, then are classified (learning, technical, decision, project, workflow, research or not useful).
   - Useful conversations become generated notes in `Knowledge/`, with the transcript linked back to the source.
   - Edits to user content are made only as proposals, and an approval is checked for staleness.
   - Every change saves a revision first.

## Continuous synchronization (ADR 0011, ADR 0012)

- A file watcher on the vault (and document roots) collects changed paths. After a short quiet period they are processed as one incremental job. A full reconciliation runs at start-up, every `Ingestion.ScanIntervalSeconds`, and after a watcher overflow. Reconciliation is the source of truth.
- Renamed, moved and restored files keep their identity, chunks and vectors. Deleted files become Missing (removed from FTS and vectors, history kept). After `Sync.MissingRetentionDays` they become Deleted.
- Edits re-embed only the chunks whose text changed.
- Knowledge built from a source is marked outdated when the source changes, and flagged when its last source disappears. Notes are never deleted automatically.
- Links broken by a rename outside Obsidian are fixed automatically in Mindora's notes, and proposed in yours.
- Processed documents get one extractive knowledge note each, under `<KnowledgeFolder>/Documents/<Project>/`.
- `mindora sync-report` shows what is missing, stale, duplicated, broken or out of step.
- Plan, traceability and the 29 acceptance tests: `sync-traceability.md`.

## Search: vector database, fusion, scores and diagnostics (release 1.6.1)

- **Vector database.** Mindora's vector database is Qdrant, running locally on 127.0.0.1:6333 (collection `mindora_chunks_bge_m3`, bge-m3 embeddings from Ollama). Mindora uses no other vector database: no Pinecone, Chroma, Weaviate or pgvector, and no cloud service.
- **Hybrid retrieval.** Hybrid retrieval is implemented. Lexical (keyword, BM25 over SQLite FTS5) and semantic (dense, Qdrant) results are combined using Reciprocal Rank Fusion (RRF, k=60) and then reranked. `Retrieval.FusionMethod` is `rrf` by default.
- **Scores are not probabilities.** A search score is a relevance score used only to rank passages (an RRF or linear fusion of keyword and dense similarity). A retrieval similarity score is not a calibrated probability that a passage or an answer is true: a 95% similarity does not mean an answer is 95% likely to be true. Whether a claim is true is decided only by checking it against the cited passages (verify_answer, the claim gate).
- **Diagnostics and the keyword-only fallback.** The MCP search response carries diagnostics. They expose the execution mode in `execution` (`hybrid`, `lexical_only`, `lexical_only_fallback`, `dense_only`, `direct_lookup` or `graph`). When dense retrieval did not run (Qdrant or Ollama unavailable), search falls back to keyword-only results and reports it: `execution` is `lexical_only_fallback`, `keyword_only_fallback` is true, `dense_error` gives the cause and `warnings` says "keyword-only results". The fallback is not silent.

## Reliability

- The job queue uses leases. Jobs interrupted by a crash are recovered at start-up, and failed jobs retry up to `MaxAttempts`.
- A single-instance mutex is held per data folder. `mindora stop` signals a graceful shutdown through a named event.
- SQLite runs in WAL mode with a busy timeout. Migrations are checksummed. The audit table is append-only (enforced by a trigger).
- A free-disk guard stops new ingestion below `Storage.MinFreeDiskMb`.
- Backups are zip files: a SQLite online backup, config and a manifest with SHA-256 hashes. A backup is verified before restore, and a pre-restore safety copy is kept. Vectors are rebuilt after a restore.

## Security

- The receiver uses the controls in ADR 0005.
- Secrets (the receiver token) are stored with DPAPI (CurrentUser) and are never logged.
- Vault paths are resolved against the vault root, and traversal, absolute paths, ADS (`:`) and device names are refused.
- The extension reads only visible page content. It strips URL queries and fragments, and sends only to loopback.
- Logs record operations and identities, never captured text.
