# Known issues

## Reviewed-notes mode (2026-12-21)
| Issue | Effect |
|---|---|
| The `iii` engine writes to `C:\Users\chris\.iii` on every start; no setting moves it | AgentMemory itself was not run; only its search classes |
| A same-user program can write the database file directly | The review gate holds only for writes through the service |
| Abstention | "Nothing found" for 21 of 32 unanswerable questions |
| Instruction-like text is found by a short phrase list | 1 of 5 test phrases not flagged |
| Native model runtime is outside Node's permission model | The network guard and file limits do not cover it |

## Confirmed by test (0.9.38, synthetic data)
| Issue | Effect |
|---|---|
| Redaction is a short list of known formats | 70 of 85 credentials and all personal data were stored |
| Session, project and commit details are not checked | A recognised token reached disk from 11 of 37 fields |
| Search text is stored and sent for embedding unredacted | A secret in a question can leave the computer if a cloud embedding service is used |
| Deletion does not follow copies | Older versions, session text, commits, lessons and audit entries remain, while the call reports success |
| Replacement works only within one agent | A Codex correction does not replace a Claude Code decision |
| Replacement by word overlap | Two different facts in similar words: the first one disappears from search |
| The top result always scores 1.0 | A caller cannot tell that nothing relevant was found |
| Search without a project returns all projects | Isolation depends on every caller passing the right name |
| Reworded questions mostly fail with keyword search | 1 of 5 |
| Memories carry no link to the session they came from | Provenance stops at agent, project and time |
| The engine writes to the real user folder | Small status files in `.iii\run` at every start |
| After a forced kill, engine processes can stay running | They must be stopped by hand |

The improved copy addresses the first four, the first only in part. The others are unchanged.

## Read in the code, not tested
- Projects are named after the git repository, so Mindora, CareerOps and AI-Assistant would all be `portfolio`.
- The published package and the main branch differ. The main branch already has a broader import rule and removes session text on deletion.

## Open in the project's tracker (read 2026-12-20, not reproduced)
[1331](https://github.com/rohitg00/agentmemory/issues/1331) Windows settings file · [1108](https://github.com/rohitg00/agentmemory/issues/1108) memory slots shared by all projects · [969](https://github.com/rohitg00/agentmemory/issues/969) hang on multibyte text · [1321](https://github.com/rohitg00/agentmemory/issues/1321) Codex prompt returned by its own recall · [1166](https://github.com/rohitg00/agentmemory/issues/1166) diagnostics pass on an empty store · [1823](https://github.com/rohitg00/agentmemory/issues/1823) request for custom redaction patterns

## On our side
Codex through FreeLLMAPI does not show MCP tools to the model. Codex could not use AgentMemory through MCP until that is solved.
