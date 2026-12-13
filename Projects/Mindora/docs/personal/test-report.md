# Mindora Personal 1.0.0: test report

Date: 2026-12-06. Machine: Windows 11 Home (10.0.26300), RTX 3050 4 GB, .NET SDK 10.0.404, Node 24.18, Ollama 0.40.21 (bge-m3, llama3.2:3b), Qdrant 1.20.3, whisper.cpp b5907 (CPU, ggml-base.en), ffmpeg 8.1.

Every result below was executed and observed on this machine. Nothing was inferred.

## 1. Backend (.NET): 147 / 147 passed, 0 skipped (now 176 / 176 with the sync tests, see section 6)

Command: `dotnet test tests\Mindora.Tests -c Release` (with Qdrant and Ollama running, so the real-service tests ran rather than skipped). Results file: `artifacts/test-results/final.trx`.

| Area | Tests | What is covered |
|---|---|---|
| Fingerprints, chunker, Obsidian parser | 16 | normalization, shingles/Jaccard/SimHash, facts and negation, heading-path chunks, code fences intact, frontmatter, wikilinks, embeds, tags, aliases |
| Dedup engine | 10 | identity/hash/fingerprint skip, update with history, link, near-duplicate merge proposal, replaced-fact and negation conflicts, additions are not conflicts, semantic proposal only |
| Ingestion pipeline and vault discovery | 13 | originals stay byte-identical (mtime too), re-scan does no work, touched-but-unchanged, rename keeps knowledge, linked copies not re-chunked, conflicting versions marked Disputed, generated notes not re-indexed, unsupported or failed inputs reported honestly, exclusions, path traversal, ADS and device names refused |
| Extraction | 9 | PDF per page and no-text-layer failure, DOCX headings/tables, XLSX sheets, HTML main content (scripts/nav stripped), binary text rejected, Windows OCR (real), blank image fails honestly |
| Real media (whisper.cpp + ffmpeg + OCR) | 3 | speech transcribed with timestamps, a video yields both the transcript and on-screen text, corrupt audio fails |
| Storage, migrations, queue, recovery, backup | 14 | checksummed migrations, append-only audit, leased job queue with crash recovery, backup, verify and restore with a safety copy, tampered backup refused |
| Retrieval logic | 25 | router strategies (including project names as personal entities), RRF and rerank, bounded agentic loop, grounding validator, citation attachment, insufficient-evidence path, conflicts surfaced |
| Real Ollama + Qdrant | 3 | bge-m3 embeddings, Qdrant upsert/query/delete, hybrid retrieval over real vectors |
| Publishing | 21 | policy matrix (refuse/auto/approval), atomic writes, revisions and restore, proposals with stale check, safe wikilink repair, conflict notices |
| Capture, receiver, conversations | 30 | payload validation, provider/host match, token/origin/size/content-type checks (via a real HTTP pipeline), duplicate and revised turns, settle-then-publish, classification, learning history, artifact dedup |
| Configuration | 1 | `MINDORA__Section__Key` environment overrides (regression test for a bug found during this work) |
| End to end | 2 | ingest → dedup → index → retrieve → cite → publish |

## 2. Browser extension

| Check | Result |
|---|---|
| `tsc --noEmit` (strict) | 0 errors |
| vitest + jsdom (synthetic DOM fixtures for ChatGPT, Claude, Gemini; queue; completion; receiver client) | 32 / 32 passed |
| `web-ext lint` on the Firefox build | 0 errors, 0 warnings, 0 notices |
| **Real browser e2e** (`scripts/test-extension-e2e.ps1`): built extension loaded into Microsoft Edge 157, real options page used to pair, synthetic fixtures served at real provider URLs by request interception, a real Mindora receiver on loopback | **Passed.** ChatGPT 2 turns, Claude 3 turns (the 4th, still-streaming turn was correctly **not** sent), Gemini 2 turns stored in the receiver database. All complete, code-block language kept. |
| **Live ChatGPT check** (`scripts/test-extension-e2e.ps1 -Live`, 2026-12-06): built extension in Edge 157, real chatgpt.com signed out, one question asked, temporary receiver | **Passed.** User turn (97 chars) and assistant turn (306 chars) stored, both complete, python code block with language kept, queue empty. This run followed a fix for ChatGPT's new message markup (`li[data-message-role]`, `/uc/` URLs), which had made capture find zero turns. |
| Same e2e in Google Chrome 157 | Not run: Chrome no longer allows loading an unpacked extension from the command line. Same Chromium build as Edge. |
| Firefox run | Not automated (lint and unit tests only). Manual load needed: see the compatibility matrix. |

The fixtures are hand-written to mirror each provider's message structure. They are not copied from real conversations. Only ChatGPT was tested live (signed out). Claude and Gemini live pages need your signed-in accounts and were not tested. Note: before 2026-12-06 the e2e script had a bug (`node @args`) that started node without the test file, so it exited 0 without running; the results above are from runs after the fix. Selectors may need updating after a provider UI change (see known limitations).

## 3. Real vault validation (read-only)

Run with `Publishing.Enabled=false` against `C:\portfolio`.

| Measure | Result |
|---|---|
| Notes discovered | 543 (after exclusions) |
| New / linked duplicates / failed | 173 / 370 / 0 |
| Chunks embedded with bge-m3 | 1,740 embedded + 465 cache hits = 2,205 vectors |
| Time | 57 s scan + about 1 m 50 s embedding (2 m 50 s total) |
| Dedup proposals | 21 near-duplicate merge proposals, 4 conflicts, 26 semantic proposals (proposals only, nothing merged) |
| Vault unchanged | **Yes.** All 165,831 files outside `Projects/Mindora` compared by path, size and timestamp before and after: 0 differences. No `Knowledge/` folder was created. |

The 370 linked duplicates are real. They are vendored third-party plugin READMEs (datepicker, font-awesome and so on) copied into several frontend projects under `Projects/*/dashboard/plugins/`. Dedup linked them instead of re-embedding them. About 47 of the 173 canonical notes are still such vendored files (see known limitations).

Sample queries (CLI, real index):

| Question | Strategy | Result | Time |
|---|---|---|---|
| How does Jarvis Home turn the TV on and off? | Hybrid | Correct facts with citations from `projects/jarvis home/docs/implementation_report.md` | 8.5 s (LLM) |
| What is the Mindora receiver port? | Hybrid (was NoRetrieval before the fix) | Retrieved Mindora docs. The old design docs do not state the port, and the answer says only what they contain. | about 10 s |
| What does the Shopify Lark tracker do? | Hybrid | The LLM reported insufficient evidence, so the answer quoted the closest excerpts with citations | 15 s |

## 4. Operations scripts

Tested against a scratch data folder (`MINDORA__DataPath`), because of the sandbox issue below:

| Script | Result |
|---|---|
| install.ps1 `-NoTask` | Published the release build, imported the existing data (DB, vectors, token, tools), kept the existing config |
| start.ps1 / second start | Healthy in under 60 s / "already running" |
| backup.ps1 (while running) | Backup created and verified (3 files, schema 1) |
| stop.ps1 | Graceful ("worker stopped gracefully"). The Qdrant child stopped too. |
| restore.ps1 | Verified, restored, pre-restore safety copy kept. Vectors re-synced from the cache (2,205 reused, 0 re-embedded). |
| restart.ps1 | Stopped and started |
| uninstall.ps1 / `-RemoveData` | Program removed and data kept / data folder removed. No processes left. |
| Logon task registration | Registered. **Starting it failed inside this sandbox**, see below. |

### Install blocker found: the desktop app's AppData sandbox

Shells started from the Claude desktop app have their `%LOCALAPPDATA%` writes silently redirected to `AppData\Local\Packages\Claude_…\LocalCache\Local`. Task Scheduler cannot see those files, so the logon task failed with "file not found".

- `install.ps1` now detects this and refuses with an explanation.
- When run from a normal PowerShell, it imports the data built here. Nothing has to be rebuilt or downloaded again.
- **The final install has to be run once by you** from a normal PowerShell window (see README-PERSONAL.md). Until then the registered task points to files it cannot see, and simply fails at logon.

## 5. Release build

- `dotnet build Mindora.sln -c Release`: 0 warnings, 0 errors.
- `dotnet publish` produces `artifacts/release/mindora/` (29 files, 41 MB, framework-dependent).
- Extension packages: `artifacts/extension/mindora-capture-chromium-1.0.0.zip` and `mindora-capture-firefox-1.0.0.zip`.

## 6. Continuous sync and Obsidian integration (added 2026-12-06)

Command: `dotnet test tests\Mindora.Tests` (Debug, run twice) and `-c Release` (once). Result each time: **176 / 176 passed, 0 skipped**. That is the 147 earlier tests plus 29 new ones. The Release build has 0 warnings and 0 errors. Results files: `artifacts/test-results/sync-final-1.trx`, `sync-final-2.trx`, `sync-release.trx`.

| Test | Result | Test | Result |
|---|---|---|---|
| PS-01 new and nested folders (reconcile + real watcher) | Passed | OB-01 discovery and conventions, vault unchanged | Passed |
| PS-02 new file | Passed | OB-02 indexing: text, links, tags, aliases, backlinks | Passed |
| PS-03 modification | Passed | OB-03/04 frontmatter, tags, aliases, wikilinks, embeds preserved | Passed |
| PS-04 fingerprint change / timestamp-only change | Passed | OB-05 manual edits detected | Passed |
| PS-05 rename | Passed | OB-06 create, rename, move, delete detected | Passed |
| PS-06 move between subfolders | Passed | OB-07 concurrent edit never overwritten | Passed |
| PS-07 folder rename | Passed | OB-08 link integrity after a move | Passed |
| PS-08 deletion and missing source | Passed | OB-09 duplicate prevention | Passed |
| PS-09 restore after deletion | Passed | OB-10 Markdown, SQLite, FTS, vectors in sync | Passed |
| PS-10 links and provenance after a move | Passed | OB-11 offline recovery | Passed |
| PS-11 only changed content reprocessed (exactly 1 chunk re-embedded) | Passed | OB-12 document knowledge published with provenance | Passed |
| PS-12 offline reconciliation | Passed | | |
| PS-13 watcher overflow recovery | Passed | | |
| PS-14 stale vector and lexical cleanup | Passed | | |
| PS-15 idempotent repeated scans | Passed | | |
| PS-16 duplicates under concurrent/repeated events | Passed | | |
| PS-17 historical knowledge preserved when sources are removed | Passed | | |

Also run by hand against a scratch vault: `mindora scan` (create, then rename recognized as "relocated"), `mindora sync-report` (broken link and missing embed reported correctly), and `mindora run` with a file created while running. The watcher picked it up about 2.5 s later, without a full scan.

Defects the new tests found, all fixed:
1. **A new chunk could lose its vector.** SQLite reused the id of a just-removed chunk, and the pending vector deletion for the old chunk then deleted the new one. New chunk ids now never collide with a pending deletion. This was possible before this work, whenever a note's last chunk changed.
2. **A link to a note at the vault root was rewritten as a path** (`[[Reference/Terms Glossary]]` instead of `[[Terms Glossary]]`). It is now treated as a bare name.
3. **Links inside Mindora-generated notes were not recorded**, so they were invisible to backlinks and link repair. They are now recorded.

Three older tests changed meaning on purpose. A rename now keeps the same source instead of creating a new one and marking the old one missing. Migration 2 exists. A generated note counts as "linked".

Not covered by automated tests: the real `C:\portfolio` with the new document ingestion (about 240 PDF/DOCX/XLSX files). This runs the first time the updated worker starts on your machine.

## 7. Defects found and fixed during validation

1. Dedup compared a note body against stored text that still had frontmatter, which lowered similarity. Frontmatter is now stripped on both sides.
2. The token regex kept trailing periods ("restart." ≠ "restart").
3. A `MINDORA__Receiver__Port`-style environment override was silently ignored. It is fixed and has a regression test.
4. An empty note stayed in "Chunked" forever. It now completes immediately.
5. Questions naming a project ("What is the Mindora receiver port?") skipped retrieval. Project folder names now count as personal entities.
6. LLM answers without `[n]` markers were always rejected, and an answer with an uncited invented sentence could pass when half the sentences were cited. Now supported sentences get citations by evidence overlap, and every factual sentence must be cited.
7. A citation written after the full stop ("… off. [2]") was duplicated.
8. Single instance was per user, not per data folder (a test instance blocked the real one). There was also no graceful stop for the headless worker, so `mindora stop` was added.
