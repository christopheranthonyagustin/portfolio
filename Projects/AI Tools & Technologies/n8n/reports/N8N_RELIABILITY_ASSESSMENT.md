# n8n reliability assessment

Date: 2026-12-14. Method: synthetic failure injection against real n8n executions (mock APIs, a development copy of the
Mindora intake), plus observations from the live instance. Details: [docs/RELIABILITY.md](../docs/RELIABILITY.md),
[test-results.md](test-results.md).

## Verified by test

| Scenario | Result | Where |
|---|---|---|
| Transient failures (2× 503) | Retried, third call succeeds | portfolio e2e 6 |
| Rate limit (2× 429) on a paginated read | Retried, event delivered | e2e 3, dev T9 |
| Duplicate delivery | Second delivery is `duplicate` | e2e 6, dev T3 |
| Checkpoint lost | Full resync, only duplicates | dev T3 |
| Expired sync token (410) | Token dropped, ATTENTION, bounded resync without changing known events | e2e 3, dev T8 |
| Intake down | Checkpoint kept for the affected calendar, re-delivered when back | dev T10 |
| Process killed, then a burst of 120 events | All 120 stored once; 32 deliveries reported failure although stored (hypothesis: timeouts) | dev T11 |
| Listing fails | Failure recorded, checkpoint not moved, next good run advances it | e2e 7; unguarded variant reproduced the defect |
| Label not resolvable / message missing | Reported as failure, never `done`; retried, then `failed` after 8 attempts | e2e 4; live: 1 action |
| Re-run of label routing | No second modify call | e2e 4 |

## Observed in production

- Gmail's per-user per-minute quota appears as a 403. Concurrent bulk work (a historical re-run while the label backlog
  was draining, and a 669-message read-back) hit it twice. The workflows retried, and then reported failure. One run
  moved a checkpoint wrongly (fixed, see the remediation report).
- 1,219 executions on day one with 3 errors. 668 label actions completed without a workflow-caused failure.

## NOT TESTED

- Error workflow triggering (the CLI does not fire it).
- n8n crash in the middle of applying labels. The lease design means an action claimed by a crashed run returns after
  10 minutes; this is reasoned from Mindora's code, not tested.
- Disk full, or SQLite corruption of the n8n database.
- Google OAuth refresh-token expiry or revocation.

## Recommendations

1. Treat any listing error as a failed run in every source workflow; keep the guard and its static test.
2. Add jitter to retries, and keep bulk jobs off the schedule of the 5-minute monitor (or lower the batch size).
3. Report a delivery timeout as "unknown" and let idempotency settle it on the next run.
4. Alert on checkpoint age greater than 2 × the poll interval and on workflows expected to be active but not.
