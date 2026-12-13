# ADR 0010: Browser extension design

- Status: Accepted
- Date: 2026-12-06

## Decision
- There is one TypeScript code base built with esbuild into two MV3 packages:
  - Chromium (service-worker background) for Chrome, Edge and Brave
  - Firefox 140+ (event-page background, `data_collection_permissions: none`)
- Provider adapters (ChatGPT, Claude, Gemini) read **visible DOM only**. All selectors live in `src/adapters/index.ts`. When no selector matches, nothing is captured, so the adapters never guess.
- A turn is sent only when it is complete: no streaming indicator, and its text is unchanged for 2.5 s. An edited or regenerated turn is sent again, and the receiver keeps the earlier text as a revision.
- A durable queue in `storage.local` coalesces captures per conversation. Retries use exponential backoff with jitter (2 s to 30 min). Payloads the receiver rejects go to a visible dead-letter list.
- The background worker is the only part that sends data, and only to loopback.

## Consequences
- A provider UI change can break capture silently, with zero turns captured. The options page shows the queue status. The fixtures and the e2e script make it quick to update the selectors.
