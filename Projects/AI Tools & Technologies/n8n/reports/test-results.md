# Test results

Run on 2026-12-14, Windows 11, Node.js 24.18.0, n8n 2.50.9 (Community), regular mode, SQLite.

## Static checks: `node --test tests/static.test.js`: 8 of 8 pass

| # | Check |
|---|---|
| 1 | Workflows exist in every category |
| 2 | Structural validity: unique node names, connections reach existing nodes, a trigger in each workflow |
| 3 | Nothing sends, deletes, trashes or archives mail; calendar access is GET only; INBOX never removed |
| 4 | Only synthetic or placeholder credential ids; no secret-like values |
| 5 | Calendar workflows save no execution data, paginate, redact private and confidential events |
| 6 | Label routing gates unresolved labels and verifies before reporting success |
| 7 | Every list node that continues on error and always outputs data feeds a guarded Code node (5 found) |
| 8 | No personal e-mail addresses in repository text |

## End to end: `node --test --test-concurrency=1 tests/e2e.test.js`: 8 of 8 pass

Each test imports the rendered workflows into the demo instance and runs them with `n8n execute` against
`examples/mock-services/mock-stack.js`.

| # | Test | Result |
|---|---|---|
| 1 | Calendar: bounded initial import, privacy redaction, exclusion marker, pagination across two calendars | pass |
| 2 | Calendar: incremental sync of an update, a cancellation and a recurring exception; second run delivers nothing | pass |
| 3 | Calendar: expired sync token (410) leads to a bounded resync without changing known events; two 429 answers are retried | pass |
| 4 | Email routing: labels created parents first, applied, read back, mirror label, Inbox kept, a missing message is never reported done, re-run is a no-op | pass |
| 5 | Orchestration: parent and published sub-workflow, 5 of 5 correlation ids returned | pass |
| 6 | Reliability: two failures then success; second delivery of a record is `duplicate` | pass |
| 7 | Reliability: an errored listing records a failure and does not move the checkpoint; the next good run does | pass |
| 8 | AI automation: 5 requests classified, high risk escalated, nothing happens without a decision, only the approved request reaches the simulated action, audit files written | pass |

Fixed during the run: the orchestration test first failed with "Workflow is not active and cannot be executed".
`publish:workflow` only queues the publication, and a server applies it on its 15-second outbox poll. The helper now
waits until the outbox is empty.

## Calendar acceptance on a development copy of the real intake service

The same calendar generator, pointed at a development instance of the intake API (not the mock's intake endpoint),
with a synthetic Google Calendar mock. Twelve scenarios:

| Case | Outcome |
|---|---|
| T1 initial import | 11 created, two calendars, pagination, private event redacted, excluded and old events skipped |
| T2 no change | incremental, nothing delivered |
| T3 checkpoint lost | full resync, 11 duplicates, no new records |
| T4 update | revision 2, revision 1 kept |
| T5 cancellation | revision 3 marked cancelled, first revision still on disk |
| T6 recurring exceptions | 2 occurrence records |
| T7 new event | created |
| T8 sync token expired | 410 detected, token dropped; resync gives 13 duplicates and 1 new (an event cancelled before it was ever imported) |
| T9 rate limited twice | retried, delivered |
| T10 intake down, then back | checkpoint kept, then the revision is delivered; a third run delivers nothing |
| T11 killed run then 120-event burst | Latest run: 120 created, 120 distinct, 0 failed. An earlier run under heavier load reported 32 failures, yet all 120 were stored once (hypothesis: client timeouts); the checkpoint was kept. |
| T12 privacy | private description in 0 notes; excluded event ingested 0 times |

## Reply triage (workflow 08)

| Suite | Result |
|---|---|
| `tests/reply-decision.test.js`: 20 brief scenarios and 4 extra checks | 24 of 24 pass |
| e2e `reply triage` (real n8n CLI against a mock Gmail and knowledge search) | pass: one verified draft in the conversation, no duplicate on re-run, owner edit untouched, owner deletion respected, 500 on create gives retry and then success, nothing sent or archived |
| Production dry run (no writes) | 166 threads; 2 wrong calls fixed before going live |
| Production live run | 181 threads; 4 drafts verified; re-runs make no duplicates |
