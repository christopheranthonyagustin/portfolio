# Compatibility matrix

| Area | Our setup | Finding | Basis |
|---|---|---|---|
| Node.js | 24.18 | Supported (20 or newer) | package file |
| Windows 11 | Native | Supported, with several open Windows issues | documentation, issues |
| Claude Code | 2.1.346 | Hooks and MCP | source |
| Codex | 0.179.0 | Hooks and MCP | source |
| Codex through FreeLLMAPI | Current default | **Recall over MCP would not work**: the gateway hides MCP tools from the model | Context7 tests |
| Other agents | - | Connectors for Cursor, Gemini CLI, Cline, Zed and others | source |
| GPU, 4 GB | 3.3 GB in use when checked | Not needed for keyword search | source |
| Ollama `bge-m3` | Running | Configurable through an OpenAI-compatible address | source, not tested |
| Qdrant | Running | Not supported as a store | source |
| SQLite | Mindora | Not used; no conflict | source |
| Ports 3111, 3113, 49134 | Free when checked | No conflict | port check |
| Obsidian | `C:\portfolio` | One-way export to its own folder. Do not use: it would create a second vault | source |
| Licence, AgentMemory | - | Apache-2.0: commercial use allowed | LICENSE |
| Licence, `iii` engine | - | Elastic License 2.0: use is allowed; offering it to others as a hosted service is not | engine/LICENSE |
