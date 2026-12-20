# Test results (2026-12-20)

All queries were generic. Claude Code 2.1.346, Codex CLI 0.179.0, Context7 server 4.9.15.

| Library | Library id | Claude Code session | Codex MCP connection |
|---|---|---|---|
| .NET | `/dotnet/docs` | Pass | Pass |
| SQLite | `/websites/sqlite_docs` | Pass | Pass |
| Qdrant | `/websites/qdrant_tech` | Pass | Pass |
| Ollama | `/ollama/ollama` | Pass | Pass |
| OpenTelemetry | `/open-telemetry/opentelemetry-dotnet` | Pass | Pass (documentation); this id was not in the general "OpenTelemetry" lookup in that run |
| n8n | `/n8n-io/n8n-docs` | Pass | Pass |
| LangGraph | `/langchain-ai/langgraph` | Pass | Pass |
| AgentMemory | `/rohitg00/agentmemory` | Pass | Pass |

"Pass" means the library was resolved and documentation came back. The Codex column was tested by calling the tools through Codex's app server, **without a model**. No version was shown for any of these libraries.

## Codex sessions with a model
| Attempt | Result |
|---|---|
| Default gateway, 2 sessions | Failed: Context7 was still connecting when the turn began. The model then searched local files for the tools |
| Default gateway, waiting for Context7, 2 sessions | Failed: the model reported that it had no Context7 tools |
| OpenAI model `gpt-5.5`, 2 sessions | Failed: not available with this ChatGPT account |
| OpenAI model `gpt-5.6-luna`, 2 sessions | Failed: usage limit reached until 15 January 2027 |

**Likely cause:** a local stub showed that Codex does send `query_docs` and `resolve_library_id`, as a tool of type `namespace`. Through the gateway, the model saw only the plain `function` tools. That points to the gateway dropping namespace tools, which would hide every MCP server in Codex, not only Context7. The gateway's code was not inspected.

**During the first failed attempt** the model listed the file names in `.codex` and read the MCP lines of `config.toml`. That output went to the gateway's provider. It contained no keys.

## Other checks
| Check | Result |
|---|---|
| Existing Claude connectors still connect | Pass |
| Existing Codex servers still listed and ready | Pass |
| Plain coding request in Claude Code makes no Context7 call | Pass (1 request) |
| `claude -p` with the default model `auto`, started from inside the desktop app | Failed: model not found, unrelated to Context7. The passing runs named `claude-haiku-5-5`. Not tested from a normal terminal |
