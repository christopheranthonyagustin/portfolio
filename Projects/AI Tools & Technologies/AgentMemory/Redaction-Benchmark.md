# Redaction benchmark

Run on 2026-12-20 with AgentMemory 0.9.38 from npm. All values are fabricated. **Baseline** is the untouched release. **Improved** is a patched copy that exists only in `poc/.cache`.

| Test | Baseline | Improved |
|---|---|---|
| Original 16 values | **7 of 16** (running server) | 16 of 16 (redactor only) |
| Expanded suite, 85 credentials | **15 of 85** | 85 of 85 |
| Personal data, 6 values | 0 of 6 | 6 of 6 |
| Ordinary technical text wrongly changed, 44 lines | 1 | 0 |
| 34 cases written to defeat the improved copy | **0 of 34** | **13 of 34** |
| Public source and documents wrongly changed, 56,152 lines | 8 | 85 |

**Do not read 85 of 85 as "fixed".** The same author wrote the suite and the redactor. The 34 cases are the better guide: more than half still get through.

## Original 16 values (baseline, kept for comparison)
Each value was sent to `POST /agentmemory/remember` on the running server. Raw result: `poc/results/baseline-16-live.json`.

Redacted (7): long `API_KEY=` value, URL credentials, OpenAI key, GitHub token, private key block, JSON password, `<private>` tag.

Stored in clear text (9):

| Escaped value | Why | Kind of failure |
|---|---|---|
| Short `DB_PASSWORD=` | The general rule needs at least 20 characters and does not allow `!` | Pattern too narrow |
| Password in a sentence | The rule needs `=` or `:` after the word | Pattern too narrow |
| SQL connection string | Same 20-character minimum | Pattern too narrow |
| Telegram bot token, Google client secret | No rule for these formats | Pattern missing |
| Email, phone, card number, name with birth date | No personal-data rules at all | Not covered by design |

These 9 were not caused by encoding or normalization. The expanded suite shows that encoding is a separate gap: the baseline caught 0 of 8 obfuscated values.

## Expanded suite by category
| Category | Baseline | Improved |
|---|---|---|
| API keys | 3/10 | 10/10 |
| Access tokens | 2/6 | 6/6 |
| Refresh tokens | 1/4 | 4/4 |
| Passwords | 0/7 | 7/7 |
| Connection strings | 1/5 | 5/5 |
| Private keys | 3/5 | 5/5 |
| Authorization headers | 1/5 | 5/5 |
| Environment variables | 0/4 | 4/4 |
| JSON and YAML | 1/7 | 7/7 |
| URL credentials | 2/5 | 5/5 |
| Multiline | 0/4 | 4/4 |
| Whitespace and separators | 0/5 | 5/5 |
| Case variations | 1/4 | 4/4 |
| Obfuscated | 0/8 | 8/8 |
| Conversation text | 0/6 | 6/6 |

38 of the 85 cases were used while building the redactor. The other 47 were run once it was frozen (checksum in `poc/results/redactor-v1.sha256`) and all passed. They were written earlier by the same author, so they are not independent.

## What still gets through the improved copy
- Passwords made only of ordinary words, or standing alone on a line.
- Keys in lower case and digits, or hexadecimal, with no label.
- Labels in other languages, for example Spanish, German or Filipino wording.
- PINs, recovery phrases, licence keys, and a key split over two messages.
- Names, addresses and bank numbers.

No pattern list can close this. A password made of ordinary words looks like ordinary words.

The first version caught 11 of 34 and changed 123 public lines. Those results led to a second version: it stopped treating `sessionId` as a secret, removed a pattern that took 2.5 seconds on a 50,000-character line, and folded look-alike letters. The 13 of 34 is therefore slightly favourable.

## Correction to the Phase 1 assessment
Phase 1 read commit `67424cb`, which has a broader rule for imports (`stripImportData`). That rule is **not in the published 0.9.38 package**, so imports use the same weak rules as everything else.

## Reproduce
From `AgentMemory/poc`:

    node scripts/install.mjs
    node scripts/server.mjs start baseline --online
    node tests/baseline16.mjs
    node scripts/server.mjs stop baseline
    node scripts/apply-improvements.mjs
    node tests/function-suite.mjs baseline all
    node tests/function-suite.mjs improved all
    node tests/original16-improved.mjs
    node tests/adversarial.mjs <folder of an AgentMemory clone>

`--online` is needed only for the first start.
