# Security and privacy

| Topic | Finding | Rule if it is ever used |
|---|---|---|
| Local use | The library needs no account or external service | Use the library, not the hosted platform |
| Tracing | The `langsmith` package is installed and loaded with LangGraph. Sending traces needs an account and key | Set no LangSmith key; turn tracing off explicitly; confirm with a network check |
| Saved state | Checkpoints hold the full state, including prompts and documents | Keep ids instead of text; set a deletion rule |
| Encryption | Off by default; an encrypting serializer exists | Use it, or protected storage |
| Loading checkpoints | Permissive by default. The docs advise `LANGGRAPH_STRICT_MSGPACK=true` to prevent code from running if the database is tampered with | Always set it |
| Repeated actions | Nodes can run again on retry or resume | Unique key for every outside action |
| Approval | `interrupt()` pauses, but does not check who answers | Authenticate the approver in our code |
| Untrusted text | No built-in protection against instructions in documents | Keep Mindora's trust boundary in front of any prompt |
| Supply chain | 42 packages | Pin versions with hashes |
