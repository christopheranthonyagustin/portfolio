# Mindora: notes for Claude Code

Local, private RAG over the owner's Obsidian vault (`C:\portfolio`). .NET 10, SQLite, Ollama (llama3.2:3b for chat/extraction, bge-m3 for embeddings), Qdrant on 127.0.0.1:6333, an MV3 browser extension for chat capture. No cloud services, no new frameworks.

## Where things are
| Area | Files |
|---|---|
| Composition, CLI commands, worker jobs, HTTP receiver | `src/Mindora.App/` `Composition.cs`, `Program.cs`, `Services.cs`, `Receiver.cs` |
| Ingestion: scan, extract, dedup, chunk | `src/Mindora.Infrastructure/Ingestion/IngestionPipeline.cs`, `Extraction/`, `Core/Dedup/` |
| n8n records (`POST /v1/records`) | `Infrastructure/Ingestion/ExternalRecords.cs` |
| Chat capture (`POST /v1/captures`) | `Infrastructure/Conversations/CaptureService.cs`, `extension/` |
| Index: embeddings, Qdrant, FTS5 | `Infrastructure/Indexing/`, `Infrastructure/Retrieval/HybridRetriever.cs` |
| Query: router, ranking, answer, citations | `Core/Retrieval/` (`AgenticRag.cs`, `QueryRouter`, `OwnerQuestions.cs`), `Infrastructure/Retrieval/NoteLinks.cs` |
| Knowledge records and reconciliation | `Core/Knowledge/Knowledge.cs`, `Infrastructure/Knowledge/` (`KnowledgeExtractor`, `KnowledgeReconciler`, `KnowledgeService`, `RecordRenderer`) |
| Database schema | `Infrastructure/Data/Migrations.cs` (migrations 1 to 6) |
| Config | `src/Mindora.Core/Options/MindoraOptions.cs`; env vars `MINDORA__Section__Key` override |
| Benchmarks | `benchmarks/retrieval/vault-v3.json` (current), `mindora eval run` |
| Audits, rehearsals, deploy | `artifacts/rag-audit/`, `artifacts/acceptance/run-acceptance.ps1`, `artifacts/deploy-combined.ps1` |

## Build and test
- Build: `dotnet build src\Mindora.App -v q` (the Debug exe is `src\Mindora.App\bin\Debug\net10.0-windows10.0.19041.0\mindora.exe`).
- **Tests for what changed: `scripts\quick-test.ps1`** (or `-Files X.cs`, `-Classes FooTests`). The whole suite (`-All`, about 1 to 2 minutes) only before a deploy or after cross-cutting changes.
- Tests that call real Ollama/Qdrant need `-Real`; they time out if a rehearsal is using Ollama at the same time. That is contention, not a bug.
- Always build tests with an `--artifacts-path` outside `src` (quick-test does), so the Debug app is not overwritten.
- No python on this machine. Windows PowerShell 5.1 reads `.ps1` as ANSI: keep scripts ASCII. sqlite3: `D:\Tools\SQLite\sqlite3.exe`.

## Live data and install (careful)
- Live data `%LOCALAPPDATA%\Mindora` and the installed app are virtualized for the Claude app shell (it sees a stale copy). Read or act on them only through an out-of-sandbox process: `Invoke-CimMethod Win32_Process -MethodName Create`.
- Never change live data, the live install, or the real vault without the owner's own typed yes. Rehearse on a copy under `%TEMP%` (see `run-acceptance.ps1`): separate data path, Qdrant collection and receiver port.
- No git commits unless asked.

## Rules already decided (do not re-investigate)
- Never delete knowledge to correct knowledge: a correction, obsolescence, addition or conflict is a new reconciliation entry and note; both values stay. AI output is never "verified".
- One pipeline, one RAG path. n8n sends normalized records to `/v1/records`; no native Gmail/Messenger connectors.
- The index must be rebuildable from the vault: `mindora reindex-from-vault`.
- Extraction model variance (llama3.2:3b, precision about 51 to 57%) is known; extraction stays off in production until accepted.
- No enterprise security, folder allowlists or retrieval restrictions. Secrets use the existing local protection.
- Do not modify the SRS or restart the CP2 decision process.

## Working economically
- Read a file once, and only the part you need (`offset`/`limit`, Grep first). Large files: `IngestionPipeline.cs`, `Program.cs`, `RecordRenderer.cs`.
- Keep command output small: `-v q`, `Select-Object -Last N`, SQL with `LIMIT`. Never print whole logs; tail or grep them.
- One task per session. Start a new session for an unrelated task instead of carrying a long context.
- Long jobs (rehearsal, benchmark) run in the background; wait for their end marker instead of polling.
