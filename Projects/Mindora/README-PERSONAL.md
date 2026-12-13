# Mindora Personal

A local, headless knowledge system for one Windows user.
- It reads your Obsidian vault, documents and media, plus your ChatGPT, Claude and Gemini conversations (captured from the browser).
- It deduplicates them and answers questions with citations, using SQLite FTS5 + Qdrant + bge-m3.
- It writes generated knowledge back to the vault only under a publishing policy with approvals.

Nothing leaves the machine. There are no paid APIs.

This folder also holds the earlier Mindora documentation baseline (the older files in `docs/`, and `sources/`, `superseded/` and the old `README.md`, which are now in `_bk/`). Mindora does not change them. The implementation lives in `src/`, `tests/`, `extension/`, `scripts/`, `config/`, `docs/adr/` and `docs/personal/`.

## Quick start

From a **normal PowerShell window** (not a terminal embedded in another app):

```powershell
cd C:\portfolio\Projects\Mindora
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
& "$env:LOCALAPPDATA\Mindora\app\mindora.exe" status
& "$env:LOCALAPPDATA\Mindora\app\mindora.exe" pair
```

Then load the browser extension (`extension\dist\chromium` for Chrome/Edge/Brave, `extension\dist\firefox` for Firefox) and paste the pairing details into its options page.

Publishing into the vault is **off** after install. See [docs/personal/operations.md](docs/personal/operations.md#turning-publishing-on).

## Documentation

| Document | Contents |
|---|---|
| [docs/personal/architecture.md](docs/personal/architecture.md) | Processes, code layout, data flow, reliability, security |
| [docs/personal/operations.md](docs/personal/operations.md) | Install, run, pair, back up, restore, troubleshoot |
| [docs/personal/compatibility-matrix.md](docs/personal/compatibility-matrix.md) | What was validated where |
| [docs/personal/known-limitations.md](docs/personal/known-limitations.md) | Honest list of gaps |
| [docs/personal/test-report.md](docs/personal/test-report.md) | Executed results |
| [docs/personal/sync-traceability.md](docs/personal/sync-traceability.md) | Continuous sync and Obsidian integration: plan, traceability, acceptance tests |
| [docs/adr/](docs/adr/) | 12 architecture decision records, including deviations |
| [config/config.example.json](config/config.example.json) | All settings with defaults |

## Build from source

```powershell
dotnet build Mindora.sln -c Release
dotnet test tests\Mindora.Tests
cd extension; npm ci; npm run check; npm run package
```

Requirements: .NET SDK 10, Node 20+ (for the extension). Runtime: ASP.NET Core 10, plus optional Ollama (bge-m3), Qdrant, ffmpeg and whisper.cpp.
