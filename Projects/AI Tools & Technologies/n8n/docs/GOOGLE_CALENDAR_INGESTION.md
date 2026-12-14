# Google Calendar ingestion

`workflows/calendar-ingestion/` holds the generator (`build-calendar.js`), the synthetic template (`calendar-google-ingestion.json`) and the production template (`calendar-google-ingestion.production-template.json`). The template has placeholder credential ids.

## 1. Flow

```mermaid
flowchart LR
  T[Schedule 15 min / Run now] --> C[Config: calendars, window, privacy]
  C --> R[Read checkpoint file] --> P[Plan per calendar:<br/>incremental with syncToken<br/>or bounded window]
  P --> F[HTTP events.list<br/>pagination pageToken<br/>retry 4x]
  F --> N[Normalize: identity, privacy,<br/>exclusions, recurrence, cancellations]
  N --> D[POST /v1/records<br/>batches of 5]
  D --> S[Summarize: advance token only<br/>if every event accepted]
  S --> W[Write checkpoint] --> ST[Write sanitized status file]
```

## 2. Identity, versions and history

| Field | Value |
|---|---|
| `source` | the account id, for example `gcal-personal` |
| `externalId` | `<calendarId>:<eventId>` (stable across edits) |
| `idempotencyKey` | `<source>:<externalId>:<event.updated>`: the same version again is a duplicate |
| `timestamp` | event start (all-day: the date at 00:00Z) |
| `metadata` | calendarId, eventId, iCalUID, status, start, end, timeZone, allDay, recurrence, recurringEventId, originalStartTime, sequence, created, updated, visibility, organizer, attendeeCount, syncMode, ingestedAt, provenance |

- **Update:** the same identity with a new `updated` value becomes a new revision that links the previous one. Nothing is overwritten.
- **Cancellation or deletion:** Google reports `status: cancelled` and the event becomes a revision whose content starts with "Status: CANCELLED, this event no longer takes place". Search and answers then stop treating it as upcoming, and history stays.
- **Recurring events:** `singleEvents=false`. The master carries the RRULE. A moved or cancelled occurrence is its own record with `recurringEventId` and `originalStartTime`.

## 3. Synchronization

| Situation | Behaviour |
|---|---|
| First run | Bounded window (`historyDays` back, `futureDays` ahead). Cancelled events are skipped: nothing earlier exists to supersede. |
| Later runs | `syncToken` only: changed, new and cancelled events since the last run |
| Token expired (HTTP 410 `fullSyncRequired`) | The token is dropped and the status becomes ATTENTION. The next run is a bounded `resync`: known events are duplicates, and cancellations are recorded. |
| Rate limit (429) or 5xx | The HTTP node retries 4 times, 5 s apart. Failure keeps the checkpoint and the next run repeats. |
| Intake down | Deliveries fail, the checkpoint is kept, and the next run fetches the same changes again (idempotent) |
| n8n killed mid-run | The checkpoint was not written, so the next run repeats. Deliveries already done come back as duplicates. |
| No `nextSyncToken` returned | Documented fallback: the next run repeats the bounded window (idempotent) |

The checkpoint is a JSON file in the n8n spool folder, one entry per calendar (`syncToken`, `lastSuccessAt`, `lastFullSyncAt`). It is written once per run, after the summary.

## 4. Privacy

- Only the calendars listed in `Config.calendars` are read. `excludeCalendars`, `excludeEventIds` and a `#no-mindora` marker in the description exclude more.
- Events with visibility `private` or `confidential` are **redacted**: the title becomes "Private event", and the description, location, organizer, attendees and link are withheld. `privateEvents: 'skip'` drops them completely.
- Attendee e-mail addresses are off by default (`includeAttendeeEmails: false`); only the count and the owner's own response are kept.
- `saveDataSuccessExecution` and `saveDataErrorExecution` are `none`, so event content never lands in n8n's execution history. The status file has counts, ids and errors only.
- Read-only end to end. Production uses the HTTP Request node with a generic Google OAuth2 credential limited to `https://www.googleapis.com/auth/calendar.readonly`. The built-in Google Calendar credential requests read-write scopes and has no sync-token operation.

## 5. Tested behaviour

Synthetic tests (`tests/e2e.test.js` here, and a 12-case acceptance run against the real knowledge system in the case study) cover:

- bounded import, pagination over two calendars, private redaction, exclusion marker;
- no-change incremental, checkpoint loss, update to revision 2, cancellation to revision 3;
- moved and cancelled occurrences, a new event;
- expired token followed by a resync, rate limiting, intake outage, a killed run followed by a re-run with no duplicates;
- a canary private string that never appears in notes or execution data.

## 6. Production setup

1. Enable the Google Calendar API in the Google Cloud project of the OAuth client.
2. In n8n, create a "Google OAuth2 API" credential with scope `https://www.googleapis.com/auth/calendar.readonly` and sign in in the browser.
3. Put its id into the production template (or select it in the editor), set `Config.calendars`, import, run once with a short window, and check the status file and the intake.
4. Publish. The schedule then runs every 15 minutes.
