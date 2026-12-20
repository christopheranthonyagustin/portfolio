# Capability matrix

| Capability | LangGraph | Local without extra services? | Do we have it already? |
|---|---|---|---|
| Branching workflow | Yes | Yes | Yes: C# code, n8n |
| Saved state between steps | Yes | Yes, SQLite | Yes: Mindora queue, n8n |
| Resume after a crash | Yes, unfinished steps run again | Yes | Yes for jobs and email stages |
| Pause for human approval | Yes, strong | Yes | Partly: n8n pattern, Mindora proposals |
| Continue from an earlier state | Yes | Yes | No |
| Retry with delays | Yes | Yes | Yes |
| Prevent duplicate actions | No, left to the author | - | Yes: unique keys |
| Tool calling | Yes | Yes, depends on the model | Limited |
| Several agents | Yes | Yes, limited by the GPU | No, and no need shown |
| Visual editor | Not in the library | - | Yes: n8n |
| Tracing | LangSmith | No, hosted | Yes: Phoenix and Langfuse, both local |
| Scheduling | Not in the library | - | Yes: n8n, Mindora worker |
| .NET | No | - | Yes: C# |
