# Implementation roadmap

Each stage needs the owner's approval. Only stage 0 is done.

| Stage | Work | Continue only if |
|---|---|---|
| 0 | Source review and assessment | Done 2026-12-20 |
| 1 | Isolated proof of concept: pinned version, own folder and ports, keyword search only, synthetic data, no hooks, no Mindora change | Isolation, supersession and secrets cases are understood; it beats today's files |
| 2 | Cross-agent test with Claude Code and Codex. Codex needs a route that shows MCP tools | Cross-agent recall at least 0.90 |
| 3 | Agent uses both MCP servers (system C) | Combined results beat each alone |
| 4 | Manual promotion of validated memories into a **test** Mindora | Ingestion test cases pass |
| 5 | Decision on real use, hooks and a Mindora adapter | Separate approval |

**Stop and reject** if any of these holds after stage 1: a result leaks between projects when the project is set, an acknowledged record is lost, or recall is not better than the baseline.

**Removal:** stop the service, remove its MCP entry, delete its folder. Nothing in Mindora depends on it.
