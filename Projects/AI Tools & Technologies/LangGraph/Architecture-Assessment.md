# Architecture assessment

## How it works
A workflow is a graph. Nodes are functions, edges choose the next node, and a shared state object passes between them. With a checkpointer, the state is saved under a `thread_id`, so a run can stop and continue later. LangChain is not required to use it, although `langchain-core` is installed as a dependency.

| Topic | Finding |
|---|---|
| Persistence | Memory, SQLite, PostgreSQL and others. The docs describe SQLite as suited to experiments and local workflows, and PostgreSQL to production |
| Durability | `sync` saves before the next step, `async` during it, `exit` only at the end |
| Human approval | `interrupt()` pauses; `Command(resume=…)` continues. Needs a checkpointer |
| Resume | **The interrupted node runs again from its start**, so actions before the pause must be safe to repeat |
| Errors | Retry rules per node (3 attempts by default), timeouts for async nodes, error handlers |
| Agents and tools | Tool calling, subgraphs and parallel branches |
| Observability | LangSmith, a hosted service, is the vendor's route. It needs an account and key |
| Deployment | As a library in our own process, free. The packaged Agent Server needs a LangSmith licence, PostgreSQL and Redis |
| Licence | Library MIT; `langgraph-api` server Elastic License 2.0 |
| .NET | **No official .NET library found.** A .NET application would call a Python service over HTTP |

## Cost on this computer
Measured in a throwaway environment, three runs, with no graph running:

| Measure | Result |
|---|---|
| Installed size with SQLite checkpointer | 41 MB, 42 packages |
| Import time | 1.2 to 1.6 seconds |
| Memory after import | 71 MB, against 13 MB for plain Python |
| GPU memory | Not used by the library itself |

The model is the real limit. The GPU had 3.3 of 4 GB in use during the check, so parallel agents would queue for the same small model. LangGraph works with Ollama through `langchain-ollama` or a direct HTTP call; neither was run here.

Sources: [overview](https://docs.langchain.com/oss/python/langgraph/overview), [checkpointers](https://docs.langchain.com/oss/python/langgraph/checkpointers), [interrupts](https://docs.langchain.com/oss/python/langgraph/interrupts), [fault tolerance](https://docs.langchain.com/oss/python/langgraph/fault-tolerance), [deployment](https://docs.langchain.com/langsmith/deployments), and the repository source.
