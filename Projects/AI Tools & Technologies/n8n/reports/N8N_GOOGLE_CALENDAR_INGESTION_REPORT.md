# Google Calendar ingestion report

Date: 2026-12-14 (updated after production activation). Design: [docs/GOOGLE_CALENDAR_INGESTION.md](../docs/GOOGLE_CALENDAR_INGESTION.md).

## Status

| Part | Status |
|---|---|
| Workflow (one generator for the production, dev and portfolio variants) | Implemented and tested |
| Synthetic acceptance against a development copy of the Mindora intake (12 cases) | **Pass**, re-run after the credential was connected |
| Synthetic tests in the portfolio suite (3 cases, real n8n against a mock) | **Pass** |
| Credential | Generic Google OAuth2. **Granted scope is exactly `https://www.googleapis.com/auth/calendar.readonly`**, read from the stored token response; only the scope fields were read, never the tokens. A read-only probe returned primary calendar, access role owner. |
| Initial production sync (30 days back, 30 days ahead, primary calendar) | **Done and validated** |
| Incremental sync | **Production active.** Published; runs every 15 minutes with the sync token. |
| Real-world updates, cancellations and recurring exceptions | **NOT TESTED in production.** None had occurred since activation, and events must not be created or edited to provoke them. Covered by synthetic tests. |

## Production results

| Measure | Count |
|---|---|
| Events discovered in the window | 12 |
| Imported (created in Mindora) | 9 |
| Updated (new revisions) | 0 |
| Skipped | 3, all cancelled before the first import (confirmed with a counts-only probe) |
| Failed deliveries | 0 |
| Redacted as private | 1 |
| Re-import without a checkpoint | 9 `duplicate`, 0 new records: deduplication confirmed |
| First incremental run | 0 changes, token advanced |

Mindora: 9 external records, 9 distinct event identities, all at revision 1. There are 9 notes under
`Knowledge/Evidence/External/gcal-personal/`, each with the provenance line "Google Calendar API v3 events.list
(read-only) via n8n workflow MindoraGCalIngst".

**Incident during the first run (fixed, nothing lost):** the 9 events were delivered, but writing the checkpoint failed
because `spool/calendar` did not exist; the Read/Write File node does not create folders. After the folder was created,
the next run re-read the window. All 9 came back as `duplicate`, and the checkpoint was written. This exercised recovery
and deduplication in production by accident. The setup steps now create the folder first.

## Mindora retrieval verification

Queries went through Mindora's own search (the MCP `search` tool on the live worker). Counts only:

| Query | Results | Calendar notes |
|---|---|---|
| "calendar events this month" | 7 | 7 |
| "meetings on my Google Calendar" | 8 | 3 |
| "what is on my schedule next week" | 6 | 0 |

Calendar notes are indexed and retrievable. Questions phrased around relative dates ("next week") do not reach them
yet. That is a Mindora retrieval finding, recorded here and not changed.

## Design (verified in tests)

- **Read-only.** HTTP Request GET on `events.list` only, with no write scopes. The n8n Google Calendar node is not used:
  it has no sync tokens, and its credential asks for write scopes.
- **Through Mindora's existing intake** (`POST /v1/records`):
  - source `gcal-personal`;
  - externalId `<calendarId>:<eventId>`;
  - idempotencyKey `<source>:<externalId>:<updated>`.

  There is no direct database access.
- **Incremental sync.**
  - The first run uses a bounded window with pagination (`maxResults=250`) and stores `nextSyncToken`.
  - Later runs use the token only.
  - A 410 response drops the token and triggers a bounded resync.
- **Updates and cancellations** become revisions, and history is kept. **Recurrence:** masters carry the RRULE, and
  exceptions are separate records.
- **Checkpoint:** a token advances only when every event of that calendar was accepted. **Rate limits:** 4 tries, 5 s
  apart.
- **Privacy:**
  - private and confidential events are redacted;
  - an exclusion marker is honoured;
  - attendee addresses are not sent;
  - no execution data is saved.

## Synthetic acceptance (latest run, 12 of 12 pass)

| Case | Outcome |
|---|---|
| T1 initial import | 11 created across 2 calendars with pagination; private event redacted; excluded and out-of-window events skipped |
| T2 no change | 0 delivered |
| T3 checkpoint lost | 11 duplicates |
| T4 / T5 update, cancel | revision 2, then revision 3 "Cancelled"; revision 1 kept |
| T6 recurring exceptions | 2 occurrence records |
| T7 new event | created |
| T8 410 | detected, token dropped; resync: 13 duplicates, 1 new (an event cancelled before the first import) |
| T9 429 twice | retried, delivered |
| T10 intake down, then back | checkpoint kept; revision delivered; re-run delivers nothing |
| T11 kill, then a 120-event burst | 120 created, 120 distinct, 0 failed (an earlier run under heavier load had 32 timeouts on stored records) |
| T12 privacy canary | 0 notes contain the private description; the excluded event was never ingested |

## Workflows added to n8n

| Id | Role | State |
|---|---|---|
| `MindoraGCalIngst` | ingestion | **active**, every 15 min |
| `MindoraGCalProbe` | read-only credential probe | inactive, CLI only |
| `MindoraGCalProbe2` | read-only counts of skip reasons | inactive, CLI only |

The probes save no execution data.
