# Reliability

What can fail in an n8n integration, what each workflow in this repository does about it, and which of those claims a test
proves. Facts marked **tested** are asserted by `tests/e2e.test.js` against a real n8n 2.x CLI and the synthetic mock stack.
Facts marked **observed** come from the production instance this project was derived from. Everything else is design intent
or a recommendation and is labelled as such.

## Failure modes and controls

| Failure | Control | Evidence |
|---|---|---|
| Transient HTTP error (503, timeout) | Node-level `retryOnFail` with `maxTries` and `waitBetweenTries` | **tested**: the flaky dependency fails twice and the third call succeeds |
| Rate limiting (429) | Retry with a wait; pagination keeps its page token across retries | **tested**: two 429 answers, then the calendar event is delivered |
| Per-user quota exhausted (Gmail answers 403 "Quota exceeded … per minute per user") | Pace bulk reads below the quota; treat the run as failed, never as "no data" | **observed**: a 669-message read-back in one run hit the quota; paced at 120 messages per run it completed |
| Listing errors, but the workflow carries on as if nothing was found | Checkpoint guard (below) | **tested** (guarded and unguarded variants), **observed** in production |
| The same record delivered twice (retry, re-run after a crash, overlapping windows) | Idempotency key `source:externalId:updated`; the receiver answers `duplicate` | **tested**: second delivery is `duplicate`; full resync after checkpoint loss yields only duplicates |
| A change to an already delivered item | New revision linked to the previous one; history kept | **tested**: update becomes revision 2, cancellation revision 3, revision 1 stays |
| Sync token expired (Google answers 410 `fullSyncRequired`) | Drop the token, record ATTENTION, next run does a bounded resync | **tested** |
| Receiver down | Delivery failures keep the calendar's checkpoint; the next run fetches the same events again | **tested** (dev acceptance T10) |
| Process killed mid-run | Checkpoint is only written after delivery; re-run re-reads and dedups | **tested** (dev acceptance T11; see the limitation below) |
| API call "succeeded" but the mailbox did not change | Read the message back and require every intended label id | **tested** with the mock; **observed** in production (668 actions, every one verified) |
| Unresolvable label name | IF gate sends it to a failure report; never reported as done | **tested** |
| Workflow error with no handler | `errorWorkflow` setting routes to a handler that records only metadata | template provided; NOT TESTED end to end (the CLI does not trigger error workflows) |

## The checkpoint guard

A list node configured with `onError: continueErrorOutput` **and** `alwaysOutputData: true` does two things when it fails:
the error item goes to the error output, and an empty item goes to the main output. If the main branch has a
"no new items: still advance the checkpoint" rule, a failed run moves the checkpoint over a window it never read.
When failures repeat for longer than the overlap window, mail is skipped silently.

The fix is a guard in the first node of the main branch:

```js
let listFailed = false;
try { listFailed = $('List Gmail').all(1).length > 0; } catch (e) { listFailed = false; }
if (listFailed) return [];          // read nothing: stop, the checkpoint does not move
```

`workflows/reliability/error-path-checkpoint-guard.json` is the minimal demonstration. The e2e test runs it once with a
failing listing (no checkpoint, a failure record) and once healthy (checkpoint advances). The same workflow with the guard
removed writes a checkpoint from an empty `{}` item. That check was run once by hand and is not part of the suite.

## Idempotency rules used throughout

1. Every delivered record carries a deterministic idempotency key derived from the source's own version marker
   (`updated` for calendar events, the message id plus label set for routing).
2. Every mailbox mutation is idempotent by construction (`messages.modify` with `addLabelIds` only; INBOX is never removed).
3. Checkpoints advance only after every item of that partition was delivered, per calendar or per account.
4. Retried runs are expected and harmless: a re-run is a no-op (**tested** for calendar and label routing).

## Known limitations

- Partial failures under load: in dev acceptance T11 (a 120-event burst), 88 deliveries reported `created` and 32
  reported failure, yet all 120 events were stored exactly once. Hypothesis: client timeouts on requests the receiver had
  completed. The checkpoint stayed put, so the next run re-reads and gets `duplicate`. Idempotency makes this safe.
  Status counts alone, however, overstate the failures.
- `retryOnFail` retries the whole node for that item; it has no jitter and no circuit breaker.
- CLI `execute` exit codes do not always reflect failure. The tests also scan the CLI log for "Execution was NOT successful".
- Execution data saved by n8n can be large: about 3.8 GB in the first production day before saving successful
  executions was switched off for the high-volume workflows.

See also [OBSERVABILITY.md](OBSERVABILITY.md) and [LIMITATIONS.md](LIMITATIONS.md).
