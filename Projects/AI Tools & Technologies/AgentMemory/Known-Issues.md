# Known issues

## Found in this review
| Issue | Effect here |
|---|---|
| Redaction misses short passwords, connection strings and some token types; no personal-data filter | Blocks automatic capture |
| Project is named after the git repository | Mindora, CareerOps and AI-Assistant would mix |
| Supersession by word overlap above 0.7 | Can replace a different fact, or miss a reworded correction |
| A memory without a project is compared with all projects | Can replace another project's memory |
| Export writes Markdown to its own folder, and no check for edited files was seen | Do not use the export |
| The short-term duplicate window is in memory | Lost on restart; event ids are needed |

## Open in the project's tracker (read 2026-12-20, not reproduced)
| Issue | Subject |
|---|---|
| [1331](https://github.com/rohitg00/agentmemory/issues/1331) | Windows: the settings file is not loaded when `HOME` is unset |
| [1108](https://github.com/rohitg00/agentmemory/issues/1108) | "Project" memory slots are shared by all projects |
| [969](https://github.com/rohitg00/agentmemory/issues/969) | Import and live capture can hang on multibyte text |
| [1321](https://github.com/rohitg00/agentmemory/issues/1321) | A Codex prompt can be returned by its own recall |
| [1166](https://github.com/rohitg00/agentmemory/issues/1166) | Diagnostics pass on an empty store, so data loss is not visible |
| [1823](https://github.com/rohitg00/agentmemory/issues/1823) | Request for custom redaction patterns |

The changelog also records that stopping on Windows takes about 60 seconds and that starting opens empty console windows.

## On our side
Codex through FreeLLMAPI does not show MCP tools to the model. Until that is fixed, Codex could record through hooks but not recall through MCP.
