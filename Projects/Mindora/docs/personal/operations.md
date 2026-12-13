# Operations guide

All commands run in a **normal PowerShell window** (Start → Windows PowerShell), from `C:\portfolio\Projects\Mindora`. `mindora` below means `%LOCALAPPDATA%\Mindora\app\mindora.exe`.

## Where things live

| What | Where |
|---|---|
| Program | `%LOCALAPPDATA%\Mindora\app` |
| Settings | `%LOCALAPPDATA%\Mindora\config.json` (layered over `app\appsettings.json`, overridable with `MINDORA__Section__Key` environment variables) |
| Database (registry, FTS, graph, queue, audit) | `%LOCALAPPDATA%\Mindora\mindora.db` |
| Vectors | `%LOCALAPPDATA%\Mindora\qdrant` |
| Logs (JSON lines, 14 days) | `%LOCALAPPDATA%\Mindora\logs` |
| Backups | `%LOCALAPPDATA%\Mindora\backups` |
| Receiver token (DPAPI, this Windows user only) | `%LOCALAPPDATA%\Mindora\secrets` |
| Media drop folder (processed then deleted) | `%LOCALAPPDATA%\Mindora\inbox` |
| Tools (qdrant, whisper, ffmpeg) | `%LOCALAPPDATA%\Mindora\tools` |
| Generated notes (when publishing is on) | `<vault>\Knowledge\…`, proposals in `Knowledge\_Mindora Proposals` |

## Dependencies

| Dependency | Needed for | Install |
|---|---|---|
| .NET 10 runtime (ASP.NET Core) | everything | `winget install Microsoft.DotNet.AspNetCore.10` |
| Ollama + `bge-m3` | semantic search | `ollama pull bge-m3` (about 1.2 GB) |
| Ollama chat model (optional) | written answers | `llama3.2:3b` is configured. Without it, answers are extractive. |
| Qdrant (Windows binary) | vector search | unzip `qdrant.exe` to `tools\qdrant\`; the installer points the config at it and Mindora starts it |
| ffmpeg + whisper.cpp + `ggml-base.en.bin` | audio and video | put them in `tools\ffmpeg\` and `tools\whisper\` |
| Windows OCR language | images | Settings → Time & language → Language → add a language with OCR |

Mindora runs without any of the optional dependencies in degraded mode (ADR 0009). `mindora status` shows which checks pass.

## Install, start, stop

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1            # build, config, logon task, start
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -EnablePublishing   # same, and allow writing Knowledge notes
powershell -ExecutionPolicy Bypass -File scripts\start.ps1
powershell -ExecutionPolicy Bypass -File scripts\stop.ps1               # graceful (mindora stop), then force if needed
powershell -ExecutionPolicy Bypass -File scripts\restart.ps1
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1          # keeps data
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveData   # final backup to Documents, then deletes data
```

The logon task is named **Mindora**. It runs as you, without elevation and hidden (`conhost --headless`), 30 s after logon, and it restarts up to 5 times after a failure. Re-running `install.ps1` updates the program and keeps `config.json` and all data.

## Pair the browser extension

1. Install and load the extension: `scripts\install-extension.ps1`, then Load unpacked `%LOCALAPPDATA%\Mindora\extension\chromium` (Chrome/Edge) or `extension\dist\firefox` (Firefox). Full steps, vault settings and troubleshooting: [browser-extension.md](browser-extension.md).
2. Run `mindora pair` and paste the URL and token into the options page that opens. Click **Test connection**.
3. The options page shows the queue: conversations waiting, last delivery, and anything the receiver rejected.

## Everyday commands

```powershell
mindora status                       # health, degraded mode, counts
mindora query "how does jarvis home turn the tv off" --trace
mindora proposals                    # pending changes waiting for you
mindora approve 12   /   mindora reject 12
mindora revisions "Projects/X/README.md"   /   mindora restore-revision 40
mindora dedup 30                     # why things were skipped, linked or flagged
mindora ingest "D:\Docs\contract.pdf"     # one-off document (original never moved or changed)
mindora verify                       # DB integrity, queue and vector consistency
mindora audit 50
mindora audit-vault                  # read-only quality audit of every note (empty, title-only, duplicates, broken links)
mindora repair-knowledge             # scan, republish Mindora's notes under the current quality rules, then audit
```

`repair-knowledge` first prints the vault, knowledge folder and publishing state it will use, and stops if publishing is off. Run it with the worker stopped (`scripts\stop.ps1`, then `scripts\start.ps1` afterwards) so the two do not write the same notes at the same time. Files already indexed that now match an exclusion rule (third-party library docs) are reported as `excluded=` in the scan line: they leave search with status Skipped, and the files are not touched.

See [knowledge-quality.md](knowledge-quality.md) for what the audit checks and the quality gate every generated note must pass.

Drop images, audio or video into the `inbox` folder to have them transcribed or OCR'd and indexed. A temp file is deleted only after its text was verified and stored (`Media.RetainRawMedia=false`).

## Turning publishing on

Publishing is off after install, so Mindora only reads the vault. To let it write generated notes and proposals:
1. Choose the location (ADR 0004). The default is `<vault>\Knowledge`. To keep everything inside the project, set `"KnowledgeFolder": "Projects/Mindora/Knowledge"` and `"ProposalsFolder": "Projects/Mindora/Knowledge/_Mindora Proposals"` (and add the proposals folder to `Vault.ExcludedRelativePaths`).
2. Set `"Publishing": { "Enabled": true }` in `config.json`, then run `scripts\restart.ps1`.

Or do both in one step from a normal PowerShell window. The script saves `config.json.bak` first, then restarts Mindora:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\set-publishing.ps1 -KnowledgeFolder "Projects/Mindora/Knowledge"
powershell -ExecutionPolicy Bypass -File scripts\set-publishing.ps1 -Off    # back to read-only
```

Your own notes are only ever changed through a proposal you approve, and a revision is saved first.

## Staying in sync with the vault (ADR 0011, ADR 0012)

Mindora watches the vault while it runs and reconciles everything at start-up, every 15 minutes, and after the watcher misses events. You do not need to run anything after editing, renaming, moving or deleting notes and documents.

```powershell
mindora scan                         # reconcile now: shows what was created, updated, renamed/moved, restored, missing
mindora sync-report                  # health: missing, unindexed, stale, duplicates, broken links/embeds, lost sources, ...
mindora sync-report --json           # same, machine-readable; also written to %LOCALAPPDATA%\Mindora\reports\sync-report.md
mindora publish-documents            # write knowledge notes for processed documents that have none yet
```

- **Renamed or moved files** keep their history and index. Links that break because a file moved outside Obsidian are fixed automatically in Mindora's notes. In your notes they come as proposals (`mindora proposals`).
- **Deleted files** become *missing*. They leave search right away, but can be brought back for `Sync.MissingRetentionDays` (30) days by restoring or moving them back. After that they are marked deleted. Notes built from them are kept and flagged in the report, never deleted.
- **A Mindora note you delete** is not recreated. Restore the file to resume updates.
- **Document notes** (`<KnowledgeFolder>/Documents/<Project>/…`) quote key points from each PDF, DOCX or XLSX, with page references and a link to the file. Turn them off with `"Publishing": { "PublishDocuments": false }`.
- Settings in `config.json` under `"Sync"`: `WatchEnabled`, `DebounceMilliseconds`, `MissingRetentionDays`, `PurgeDeletedContent`, `MaxFilesPerPass`, `TempRetentionHours`.

## Backup and restore

```powershell
powershell -ExecutionPolicy Bypass -File scripts\backup.ps1             # safe while running; verified after writing
powershell -ExecutionPolicy Bypass -File scripts\restore.ps1 -Backup "%LOCALAPPDATA%\Mindora\backups\mindora-backup-….zip"
```

- A backup contains the database (SQLite online backup), the config and a manifest with SHA-256 hashes. The 10 newest are kept.
- Restore verifies the archive, stops Mindora, keeps a pre-restore safety copy and restarts.
- Vectors are rebuilt from the embedding cache, so no re-embedding is needed for unchanged text.
- The vault itself is not part of the backup. It is your Obsidian folder, so back it up as you do today (it is a git repository).

## Troubleshooting

| Symptom | Check |
|---|---|
| The extension shows "receiver unreachable" | `mindora status`. Is the task running (`Get-ScheduledTask Mindora`)? Run `scripts\start.ps1`. |
| The extension shows "token is wrong" | `mindora pair`, then paste the token again |
| No new captures from one provider | Its page markup probably changed. Update the selectors in `extension/src/adapters/index.ts`, `npm run check`, then reload the extension. |
| `vector_store` unavailable | Is `tools\qdrant\qdrant.exe` present? Is port 6333 free? Search falls back to lexical meanwhile. |
| `embeddings` unavailable | Is Ollama running (`ollama list` shows bge-m3)? |
| The logon task fails with 0x80070002 | It was installed from a sandboxed terminal. Re-run `install.ps1` from a normal PowerShell. |
| The disk is low | Ingestion pauses below `Storage.MinFreeDiskMb` (2 GB). Free space, then `mindora scan`. |
| A wrong merge/conflict flag | `mindora dedup` explains each decision. Nothing is ever deleted or merged automatically. |

Logs: `%LOCALAPPDATA%\Mindora\logs\mindora-YYYYMMDD.log`. They contain operations and identities, never captured text.

## Tests

```powershell
dotnet test tests\Mindora.Tests                    # real-service tests skip when Qdrant/Ollama/tools are absent
cd extension; npm ci; npm run check                # typecheck, unit tests, build, Firefox lint
powershell -ExecutionPolicy Bypass -File scripts\test-extension-e2e.ps1   # real Edge + temporary receiver
```
