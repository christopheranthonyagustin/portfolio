# Redaction benchmark

Status on 2026-12-20: **baseline reproduced; expanded suite and improved copy not started.** All values are fabricated.

## Baseline: 16 values through a running AgentMemory 0.9.38

Each value was sent to `POST /agentmemory/remember`, then checked in the stored memory and in the files on disk. Raw result: `poc/results/baseline-16-live.json`.

7 were redacted: long `API_KEY=` assignment, URL credentials, OpenAI key, GitHub token, private key block, JSON password, `<private>` tag.

9 were stored in clear text, in `mem%3Amemories.bin`. This matches the earlier result from calling the redaction function directly.

| Escaped value | Why (read from `src/functions/privacy.ts`) | Kind of failure |
|---|---|---|
| Short `DB_PASSWORD=` | The generic rule needs 20 or more characters and does not allow `!` | Pattern too narrow |
| Password in a sentence | The generic rule needs `=` or `:` after the keyword | Pattern too narrow |
| SQL connection string | Same 20-character minimum | Pattern too narrow |
| Telegram bot token | No rule for this format | Pattern missing |
| Google client secret | No rule for this format | Pattern missing |
| Email, phone, card number, name with birth date | No personal-data rules at all | Not covered by design |

None of these 9 was caused by encoding, normalization or preprocessing. Encoded and obfuscated forms have not been tested yet.

Design weakness seen in the code: redaction is a list of known formats, so anything unknown is stored. The import path uses a broader key/value rule (`stripImportData`) than the live write path (`stripPrivateData`). That difference was read, not tested.

## Isolation check

- App, engine, database and npm cache are in `poc/.cache`, a folder name on Mindora's default exclusion list and ignored by git.
- The server listened only on 127.0.0.1 (ports 3611 and 49634 seen) and answered 401 without its key.
- One connection snapshot showed no remote connections. Outbound traffic was not blocked or monitored continuously. The first start downloads the engine and two workers.
- **Leak found:** the engine created `C:\Users\chris\.iii\run\engine-23572-49634.json` (69 bytes) in the real home folder although the PoC sets its own `USERPROFILE`. It has been left in place.

## Reproduce

From `AgentMemory/poc`:

    node scripts/install.mjs
    node scripts/server.mjs start baseline --online
    node tests/baseline16.mjs
    node scripts/server.mjs stop baseline

`--online` is needed only for the first start. A start without it has not been tried yet.

## Remaining

Expanded security suite; tracing redaction through logs, metadata, search and deletion; improved isolated copy; memory scenarios; performance; Mindora compatibility update; remaining documents and the final recommendation.
