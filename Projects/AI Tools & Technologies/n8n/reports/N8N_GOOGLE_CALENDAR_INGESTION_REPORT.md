# Google Calendar ingestion report

Date: 2026-12-14. Design: [docs/GOOGLE_CALENDAR_INGESTION.md](../docs/GOOGLE_CALENDAR_INGESTION.md).

## Status

| Part | Status |
|---|---|
| Workflow (generator with production, dev and portfolio variants) | Done |
| Synthetic tests against a development copy of the Mindora intake (12 cases) | **Pass** |
| Synthetic tests in the portfolio suite (3 cases, real n8n against a mock) | **Pass** |
| Production sync over a limited window | **NOT RUN: blocked.** n8n has no Google credential with `calendar.readonly`. Creating one needs the owner's browser consent, and the Calendar API must be enabled in the Google Cloud project. |

## Design decisions (verified in tests)

- **Read-only.** HTTP Request nodes, method GET, on `events.list` only. A generic Google OAuth2 credential limited to
  `calendar.readonly`. The n8n Google Calendar node was not used: it lacks sync tokens, and its credential asks for
  write scopes.
- **Through Mindora's existing intake.** `POST /v1/records`, with source `gcal-<account>`, externalId
  `<calendarId>:<eventId>` and idempotencyKey `<source>:<externalId>:<updated>`. There is no direct database access.
- **Incremental.**
  - The first run uses a bounded window (30 days back, 180 ahead), paginated with `maxResults=250`.
  - It stores `nextSyncToken` per calendar; later runs use the token only.
  - A 410 drops the token, and the next run does a bounded resync, where known events come back as `duplicate`.
- **Updates and cancellations become revisions.** Mindora keeps every revision. A cancellation becomes a revision that
  says CANCELLED; nothing is deleted.
- **Recurrence.** `singleEvents=false`: masters carry their RRULE; modified or cancelled occurrences are separate records
  linked by `recurringEventId`.
- **Checkpointing.** A JSON file per account in the spool folder. A calendar's token advances only when every event of
  that calendar was accepted.
- **Rate limits.** 4 tries, 5 s apart, on 429 and 5xx. Batches of 5 deliveries.
- **Privacy.**
  - Private and confidential events are reduced to "busy" with a time.
  - Events marked `#no-mindora`, or listed by id, are excluded.
  - Attendee addresses are not sent.
  - The workflow saves no execution data on success or error, and a sanitized status file replaces the logs.

## Test evidence (synthetic)

| Case | Outcome |
|---|---|
| Initial import | 11 created across 2 calendars with pagination; private event redacted; excluded and out-of-window events skipped |
| No change | 0 delivered |
| Checkpoint lost | 11 duplicates |
| Update / cancel | revision 2, then revision 3 "Cancelled"; revision 1 kept |
| Recurring exceptions | 2 occurrence records |
| 410 | detected, token dropped; resync: 13 duplicates, 1 new (an event cancelled before first import) |
| 429 twice | retried, delivered |
| Intake down / back | checkpoint kept / revision delivered |
| Kill and burst of 120 | all 120 stored once; 32 deliveries reported failure although stored (hypothesis: timeouts) |
| Privacy canary | 0 notes contain the private description; 0 occurrences in saved executions |

Measurement: a run takes 11 to 18 s against the mock, and 66 s for the 120-event burst.

A finding from the dev runs: CLI-started executions were still stored (46 of them), although saving was set to `none`.
They held no event content (canary count 0).

## To finish production (owner action needed)

1. Enable the Google Calendar API for the OAuth client's project.
2. In the n8n editor, create a "Google OAuth2 API" credential named for calendar, with scope
   `https://www.googleapis.com/auth/calendar.readonly`, and sign in.
3. Then build the live variant with that credential id, import it inactive, and run it once with a 7-day window. Check
   the status file and the Mindora records, and publish.
