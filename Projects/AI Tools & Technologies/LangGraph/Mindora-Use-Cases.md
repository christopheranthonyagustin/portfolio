# Mindora use cases

| Use case | Today | Would LangGraph help? | Verdict |
|---|---|---|---|
| Multi-step retrieval | C# agentic loop with limits on time and rounds | Same loop in another language, plus a network call | No |
| Query planning | Query Router, rule-based | Could ask the model; slower and less predictable on a 3B model | No |
| Evidence validation | Claim and citation checks | Only the order of steps, not the checks | No |
| Retrieval fallback | Falls back to keyword search | Already present | No |
| Memory-aware workflows | None | Possible, but the open question is the memory, not the orchestration | Not yet |
| Ingestion | Queue, leases, unique keys, n8n | Duplicates it; see the [ingestion assessment](../AgentMemory/Mindora-Ingestion-Compatibility-Assessment.md) | No |

An internal review on 13 December 2026 reached the same result: Mindora's measured defects were in logic and data quality, not orchestration. Nothing found now changes that.

**Reconsider when all three are true:**
1. a workflow must survive restarts or wait for approval over days;
2. it has more than about five branches;
3. the C# or n8n version has a measured failure that a small fix cannot solve.
