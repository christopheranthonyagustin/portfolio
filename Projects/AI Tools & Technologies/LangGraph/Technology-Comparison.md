# Technology comparison

| | Mindora Query Router | AgentMemory | n8n | Temporal | Semantic Kernel / Agent Framework | LangGraph |
|---|---|---|---|---|---|---|
| Main job | Choose how to answer | Remember sessions | Connect services | Reliable long workflows | AI features in .NET | Stateful agents |
| Language | C# | TypeScript | Visual, JavaScript | Many, including .NET | .NET, Python | Python, JavaScript |
| Saved state | Not needed | Memory store | Run history | Full history | Checkpoints in Agent Framework workflows | Checkpoints |
| Human approval | No | No | Yes | Yes, by signals | Yes in Agent Framework | Yes |
| Extra service | None | Node and engine | Already running | Server; PostgreSQL or MySQL to keep data | None | Python service |
| Licence | Own code | Apache-2.0, engine ELv2 | Not reviewed here | MIT | MIT | MIT |
| In use here | Yes | No | Yes | No | No | No |

Temporal's server and .NET library are MIT-licensed. Its [documentation](https://docs.temporal.io/self-hosted-guide/small-deployment) limits SQLite to development.

Microsoft now presents [Agent Framework](https://devblogs.microsoft.com/agent-framework/microsoft-agent-framework-version-1-0/) as the successor to Semantic Kernel; version 1.0 came out in April 2026. Its repository has .NET samples for checkpoints with human approval. **If a .NET project here ever needs LangGraph's features, look at this first**, and use it for the planned Semantic Kernel investigation.

## What LangGraph does better
- Agent loops whose next step depends on model output.
- Pausing inside such a loop for days, then continuing.
- Going back to an earlier state to try another path.

## What it does not solve
- Retrieval quality, wrong refusals or weak evidence in Mindora.
- The limits of a 3B model on a 4 GB GPU.
- Connections to Gmail or Calendar, which n8n has.
- Duplicate protection, which the author must build.
