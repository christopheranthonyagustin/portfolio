# Security and privacy

## Redaction test
We ran AgentMemory's own `stripPrivateData` function on 16 synthetic values. No server was installed.

| Removed (7) | **Kept (9)** |
|---|---|
| Long `API_KEY=` value | Short password: `DB_PASSWORD=…` |
| Login inside a URL | Password in a sentence |
| OpenAI key | Password in a SQL connection string |
| GitHub token | Telegram bot token |
| Private key block | Google client secret |
| JSON `"password"` field | Email address |
| Text in `<private>` tags | Phone number |
| | Card number |
| | Name with birth date |

The hooks add a check on field names, which this test did not cover. The result is still clear: **automatic capture would not meet the rule "never capture secrets or personal information".**

## Assessment
| Topic | Finding | Needed before use |
|---|---|---|
| Local-only | Possible: LLM and cloud embeddings are off until chosen | Keep both off; block outbound traffic during the test |
| Outbound | Package and engine downloads; a model download if `local` embeddings are chosen | Pin versions |
| Access | It generates an API secret in the user profile; clients send it as a bearer token | Never set the listener to a public address |
| Isolation | Its README says project and agent filters only narrow results | Separate data folder per sensitive project |
| Tool output | Up to 8,000 characters of file contents or command output per call | No hooks, or an allow-list of tools |
| Retention | Low-importance observations are removed after 180 days; memories stay unless given a lifetime | Set a retention rule |
| Deletion | A memory, observation or session can be deleted, with an audit entry | Test that search no longer returns it |
| Correction | By word overlap; can miss or wrongly replace | Review replacements |
| Instructions hidden in memories | One section is labelled "data, not instructions". This label was not found on every path | Keep automatic context injection off (the default) |
| Supply chain | No lockfile in the repository, version ranges, a downloaded program | Pin, and install in an isolated folder |

## Rules for any test
1. Synthetic data only.
2. No hooks in real projects.
3. Retrieved memories are evidence to check, never commands to run.
