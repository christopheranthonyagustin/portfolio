# ADR 0007: SQLite for registry, graph, FTS5, queue and audit

- Status: Accepted
- Date: 2026-12-06

## Decision
One SQLite database (WAL mode) holds:
- sources, versions, chunks, FTS5, embeddings cache
- link/tag/alias graph, dedup decisions, captures, conversations, artifacts, proposals, revisions
- the durable job queue (leases) and an append-only audit table (an update trigger refuses changes)

Qdrant holds vectors only. Those vectors are derived data and are rebuilt from SQLite when lost.

The graph is stored in tables rather than a graph database. At personal scale (thousands of notes), one-hop neighbour queries in SQLite take milliseconds.

## Consequences
- A backup is one SQLite online backup plus a manifest. A restore clears `vector_sync`, so vectors are re-embedded (cached embeddings are reused).
- Deleted chunks leave tombstones (a trigger), so orphan vectors are removed from Qdrant.
