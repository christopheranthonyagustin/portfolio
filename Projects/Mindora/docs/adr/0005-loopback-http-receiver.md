# ADR 0005: Loopback HTTP receiver instead of native messaging

- Status: Accepted
- Date: 2026-12-06

## Context
The extension must deliver captures to the local worker. There are two options:
- **Native messaging.** This needs a registry entry for each browser and launches a host process per browser.
- **A local HTTP receiver.**

## Decision
Kestrel listens on `127.0.0.1:47821` only. Controls:
- A bearer token, compared in constant time and stored with DPAPI (CurrentUser).
- Only extension origins are accepted (web pages are always refused), with an optional exact allow-list.
- JSON only, at most 2 MB, and schema validation (provider and host must match, safe ids, role whitelist).
- Every rejection is audited.

The extension only POSTs to loopback addresses. It strips query strings and fragments from URLs.

## Consequences
- One mechanism works for Chrome, Edge, Brave and Firefox, with no registry changes.
- Another local process that can read the user's DPAPI secrets could also post captures. This is the same trust boundary as the user account.
- If the worker is down, captures wait in the extension's durable queue and retry with backoff.
