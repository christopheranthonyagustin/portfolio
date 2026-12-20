# Known issues

| Issue | Effect |
|---|---|
| No official .NET library found | A second runtime and a network boundary for Mindora |
| An interrupted node runs again from its start | Actions can repeat |
| SQLite is described for local and experimental use | Durable production use points to PostgreSQL |
| Checkpoint loading is permissive by default | Strict mode must be set |
| Timeouts work only for async nodes | Synchronous model calls need their own timeout |
| The packaged server needs a licence, PostgreSQL and Redis | Not suitable for a local-first setup |
| Tracing is built around a hosted service | Local tracing needs extra setup |

## Limits of this investigation
- No graph was run. Recovery, speed and Ollama were not tested.
- The documentation address for "durable execution" returned the persistence page; the durability facts come from the checkpointer page and the source.
- Open issues in the project's tracker were not reviewed.
