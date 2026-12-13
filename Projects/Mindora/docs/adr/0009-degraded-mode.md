# ADR 0009: Degraded mode instead of hard failure

- Status: Accepted
- Date: 2026-12-06

## Decision
Mindora keeps working when an optional dependency is missing, and it says so:

| Missing | Effect |
|---|---|
| Qdrant | Retrieval falls back to SQLite FTS5 (lexical). Vectors are queued and synced later. |
| Ollama / bge-m3 | No embeddings. Lexical retrieval only. Pending items are embedded when Ollama returns. |
| Chat model | Answers are extractive (quoted evidence with citations), never invented. |
| Windows OCR language | Images are recorded as `Unavailable`. |
| ffmpeg / whisper | Audio and video are recorded as `Unavailable`. |

`mindora status` reports each check and whether degraded mode is active.
