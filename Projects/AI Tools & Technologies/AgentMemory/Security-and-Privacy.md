# Security and privacy

Tested on 2026-12-20 in an isolated copy with synthetic data. **AgentMemory must not receive real sessions.**

## The seven questions
| Question | Baseline 0.9.38 | Improved PoC copy |
|---|---|---|
| Redacted before it is stored? | Content fields yes, details no. 11 of 37 fields left a recognised token on disk | 0 of 37 on disk |
| Redacted before embedding? | Stored text yes. **Search text and the enrich fields no:** 5 fields reached the embedding service unredacted | 0 of 37 |
| Can secrets stay in metadata or logs? | Yes: working folder, project, session id, commit branch, repository, author and files. A session id also reached the log and a file name | None found. A request whose identifier holds a secret is refused |
| Can they be read back? | Yes, through the export and the database files. The 9 missed values are plain text in `mem:memories.bin` | Only values the redactor does not recognise |
| Same rules on every route? | No | Yes, at one entry check and again before storage |
| Do encoded forms bypass it? | Yes: 0 of 8 caught | 8 of 8 in the suite. Other disguises still pass |
| Does deletion remove everything? | **No**, see below | Yes in the cases tested |

In total, 14 of the 37 baseline fields leaked. The test used a GitHub-format token, which the baseline does recognise. These leaks are therefore missing checks, not missing patterns.

## Deletion
Each call reported success and no failures.

| Forgotten | Still present in the baseline |
|---|---|
| The current version of a corrected memory | The earlier version, on disk and in the export |
| One event | Its text, copied into the session record |
| A whole session | Linked commit message, lesson, remembered search and audit entry |

None of these came back in search. The improved copy removed them all. Freed space inside binary files was checked by searching for the text, not by forensic recovery.

## Design weaknesses behind the failures
1. **It stores whatever it does not recognise.** Safety depends on knowing every secret format in advance.
2. **Checks are attached to chosen functions and fields.** A new field or route is unprotected until someone remembers it.
3. **Copies are not tracked.** Text is copied into sessions, lessons, audit entries and older versions, and deletion does not follow the copies.
4. **The search text is treated as harmless.** It is stored and can be sent outside.
5. **No review step.** Nothing is held back when the check is unsure.
6. **Stored instructions are not marked.** "Ignore all earlier instructions…" was saved with no flag.

## What the improved copy changes
`poc/scripts/apply-improvements.mjs` lists every change:
- One layered redactor that uses names, shapes, randomness, wording and decoding.
- One check at the entry and a second before storage and before embedding.
- No search text in the audit log.
- Deletion that follows earlier versions, session text, commits and lessons.

Weaknesses 1, 5 and 6 remain. The safer design is to store only short notes that a person has approved, not raw sessions.

## Isolation and network
- **Listening:** only on 127.0.0.1 in the checks made. A request without the key got 401.
- **Outbound:** the first start downloads the engine and two workers. Later starts worked with the proxy variables pointed at a dead address. Six samples during the improved performance run showed no outside connections. This is not a firewall block, and a program can ignore proxy settings.
- **Outside the folder:** the engine writes a small status file to the real `C:\Users\chris\.iii\run` at every start, even with its own `USERPROFILE`. The files hold a process id, a local address and a time.
