# Production evidence (counts only)

From the deployment this project was derived from: a self-hosted n8n 2.50.9 instance that routes one personal Gmail
account for a local knowledge application. No message ids, subjects, senders or bodies are reproduced here.

## Problem

A Gmail search for `label:work` returned nothing, although the owner's "Work" label existed.

## Root cause (verified from executions and the mailbox)

1. The label-routing workflow had never been activated: 0 executions, and 664 label actions were waiting.
2. The classification is written as nested labels (`Mindora/<Category>/<Subcategory>`). A search for `label:work` only
   matches the top-level "Work" label, and a parent label's view never includes its children's messages.
3. A latent defect: when a label name could not be resolved to an id, the workflow sent an empty change and reported
   the action as done.

## Fix

- Strict label resolution. Parent labels are created first. Unresolved names become a reported failure.
- Every change is read back, and every intended label id must be present before the action is reported done.
- The classification is also mirrored into the owner's existing top-level Work and Personal labels. These are never
  created and never removed. This is an interpretation of intent and the owner can switch it off.
- Inbox is never removed (no routing rule asks for archiving).
- The workflow was activated, and the backlog drained in batches of 20 every 2 minutes.

## Before and after (read-only verification against the real mailbox)

| Measure | Before | After |
|---|---|---|
| Label actions done / failed / pending | 0 / 0 / 664 | 668 / 1 / 0 |
| Messages carrying every intended label (read back) | n/a | 668 of 668 still existing |
| `label:work` results | 0 | 16 (12 Project Updates, 4 Meetings) |
| "Work" label message total | 0 | 16 |
| Mindora labels | none | 32 (with parents), 116 messages flagged Reply Needed, 75 Security Review |
| Sample messages in Inbox before that are still in Inbox | 61 of 61 | 61 of 61 |
| Checked messages removed from Inbox | n/a | 0 |
| Inbox message total | 53,957 | 53,964 (new mail) |

The one failed action belongs to a message that no longer exists (the API answers 404). It was retried 8 times and
then left as failed. It was never reported as done.

A bulk read-back of 669 messages in one run exceeded Gmail's per-user, per-minute quota (a 403). Paced at 120 messages
per run with a pause between runs, it completed.

## Second defect found while verifying

Re-running the historical import during the label backlog drain hit the same per-minute quota. Because the listing
node both continued on error and always produced output, an empty item reached the "no new mail" branch, and the
checkpoint advanced over a window that had not been read. The 2-day overlap of the monitor meant nothing was lost this
time. Repeated failures for longer than the overlap would have skipped mail silently. The guard described in
[RELIABILITY.md](../docs/RELIABILITY.md#the-checkpoint-guard) is now in the four listing workflows.

## Execution data volume

On the first production day, before saving of successful executions was turned off for the three high-volume
workflows, about 3.8 GB of execution data were stored (1,219 executions, 3 errors).

## Google Calendar (production active since 2026-12-14)

| Measure | Value |
|---|---|
| Credential scope granted | exactly `calendar.readonly` |
| Window of the first import | 30 days back, 30 days ahead, primary calendar |
| Discovered / imported / updated / skipped / failed | 12 / 9 / 0 / 3 (cancelled before import) / 0 |
| Redacted private events | 1 |
| Re-import without a checkpoint | 9 duplicates, 0 new |
| Incremental run | 0 changes |
| Retrieval (calendar notes among results) | 7 of 7, 3 of 8, 0 of 6 (relative-date question) |

The first run delivered its events, but could not write its checkpoint because the spool sub-folder was missing.
The next run re-read the window, and every event came back as `duplicate`. That was an unplanned but real recovery test.

## Outlook

DEFERRED: no company mailbox yet. No Outlook credential, run or activation.

## Gmail reply triage and drafts (workflow 08, production active since 2026-12-14)

| Measure | Value |
|---|---|
| Threads triaged | 181 (last 30 days, plus older threads that carried the old Reply Needed flag) |
| Decisions | 4 reply required, 7 action required, 57 informational, 82 promotional, 10 irrelevant, 21 already replied, 0 uncertain |
| Drafts | 4, each read back from Gmail inside its conversation. `in:drafts` = 4. |
| Re-runs | 4 duplicates prevented per run, 0 new drafts |
| Reply Needed flag | 124 messages before, 7 messages in 4 threads after |
| Action Needed flag | 7 messages |
| Sent or deleted by the workflow | 0 |
