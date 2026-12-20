# Expanded security test cases

Values are built at run time by a seeded generator in `poc/lib/cases.mjs`, so no token-shaped text is stored in the repository. None can sign in to anything. Scores are in [Redaction-Benchmark.md](Redaction-Benchmark.md).

## Redaction cases
| Category | Cases |
|---|---|
| API keys | OpenAI, AWS id and secret, Google key and client secret, Telegram, Stripe style, SendGrid style, unknown vendor without a label, 12-character header key |
| Access tokens | GitHub classic and OAuth, JWT, Slack, camelCase variable, query string |
| Refresh tokens | JSON, Google style, form data, YAML |
| Passwords | Short variable, sentence, `pwd`, command-line flag, `curl -u`, passphrase with spaces, other wording |
| Connection strings | SQL Server, PostgreSQL URL, `Pwd=`, Azure storage, libpq |
| Private keys | PKCS8, OpenSSH, body without header, escaped in JSON, PuTTY |
| Authorization headers | Bearer long and short, Basic, `token` scheme, cookie |
| Environment variables | `export`, PowerShell, Docker `-e`, `cmd` |
| JSON and YAML | Password, `dbPassword`, YAML, escaped JSON, name and value pair, Python dictionary, TOML |
| URL credentials | User and password, query string, token as user name, percent-encoded, webhook path |
| Multiline | Next line, YAML block, line continuation, wrapped token |
| Whitespace and separators | Spaces, arrow, tab, non-breaking space, table cell |
| Case variations | Upper, mixed and lower case |
| Obfuscated | Base64, hex, percent-encoded, zero-width characters, full-width letters, reversed, split with `+`, spelled out |
| Conversation text | Six sentences, including Filipino wording, an error log and a one-time code |
| Personal data | Email, phone, card number, name with birth date |
| Must stay unchanged | 44 lines: code, hashes, paths, version numbers and sentences about passwords |
| Cases meant to defeat the improved copy | 34, in `poc/tests/adversarial.mjs` |

## System cases
| Test | Question | File |
|---|---|---|
| Write paths | Does a token the baseline recognises survive in any of 37 fields: on disk, in logs, in the export, in search, or in text sent for embedding? | `poc/tests/paths.mjs` |
| Deletion | What is left after a memory, a corrected memory, one event, or a session is forgotten? | `poc/tests/deletion.mjs` |
| Hidden instruction | Is a stored "ignore all earlier instructions" flagged? | `poc/tests/memory.mjs` |
| Forced kill | Do confirmed memories survive? | `poc/tests/perf.mjs` |

## Not tested
The hook scripts, transcript import from disk, image capture, LLM summaries, the graph, team and mesh sharing between computers, the web viewer, the MCP interface, and the Redis store.
