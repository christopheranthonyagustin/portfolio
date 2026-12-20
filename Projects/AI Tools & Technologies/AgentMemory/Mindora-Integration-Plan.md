# Mindora integration plan

**Status: proposal. Nothing here is implemented or approved.**

## Principle
Keep two systems and connect them at the edges. Mindora's database, Qdrant collection, router and ingestion stay as they are.

```text
Claude Code / Codex ── save and recall ──> AgentMemory (own store)
        │                                        │
        │ existing MCP                           │ reviewed conclusions only
        v                                        v
     Mindora <── POST /v1/records ── promotion adapter (new, small)
```

## Step A: let the agent combine results
The agent calls both MCP servers and shows the two sets of evidence separately. This needs **no change in Mindora**, and it tests whether combined retrieval is useful before any code is written.

## Step B: a retrieval adapter, only if A shows a measured gain
- A read-only client in Mindora's query path that calls AgentMemory's search, off by default, with a short timeout.
- Used only for questions about coding history, and always with a project filter.
- Results keep their origin label, time, session and project. They are treated as untrusted text and pass through Mindora's existing trust boundary.
- Merge by rank, not by score.
- If AgentMemory is down, Mindora answers as it does today.

## Step C: promotion into the vault
- A person picks a memory. Nothing is exported automatically.
- The adapter redacts, then sends it to Mindora's existing `/v1/records`, which creates a new note and never overwrites one.
- Adding to an existing project note stays a manual edit, or a Mindora proposal the owner approves.

Details are in the [ingestion assessment](Mindora-Ingestion-Compatibility-Assessment.md).
