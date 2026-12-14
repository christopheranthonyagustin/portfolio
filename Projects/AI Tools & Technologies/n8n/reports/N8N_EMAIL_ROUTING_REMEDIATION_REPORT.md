# n8n email routing remediation report

Date: 2026-12-14. Instance: self-hosted n8n 2.50.9 (Community, SQLite, loopback), Mindora knowledge application.
Scope: Gmail account `gmail-personal`, **production active**. Outlook account `outlook-work` is **DEFERRED** (section 6).
This report gives counts only. Message ids, subjects and senders stay out of the repository.

## 1. Problem

A Gmail search for `label:work` returned "no conversations", although the label Work existed.

## 2. Evidence chain (verified)

| Step | Check | Finding |
|---|---|---|
| Classification | Mindora `email_messages` and `email_actions` | Messages were classified: 16 Work, 315 Reference, 138 Job Applications, 77 Spam and others. 664 label actions were `pending`; none were done. |
| Action queue → n8n | n8n `execution_entity` for workflow 07 Gmail | 0 executions. The workflow existed but had never been activated. |
| Mailbox | Read-only verification workflow (labels list, per-label totals, sampled messages, searches) | No `Mindora/*` labels existed. The owner's own top-level labels Work, Personal and Receipts all had 0 messages. |
| Label scheme | Mindora `EmailProcessor` label format | Labels are nested: `Mindora/<Category>/<Subcategory>`. `label:work` matches only a top-level label named Work. |
| Workflow logic | Workflow 07 definition | Latent defect: names that did not resolve to label ids were dropped, so an empty `addLabels` call went out and the action was reported `done`. |

**Root cause:** the label workflow was never activated. The way the search reached the classification was also wrong:
`label:work` cannot match nested labels. A third defect would have reported failures as successes once the workflow ran.

## 3. Changes

1. Backup before any change: online SQLite backup (quick_check ok), encryption key file, and a JSON export of all workflows.
   The backup's checksum file is incomplete because it hashed itself while it was open. Regenerating it is a follow-up.
2. Workflow 07 Gmail, rebuilt from a generator:
   - "Missing labels" creates parent levels first, and only names under `Mindora`;
   - strict "Resolve ids" with an "All labels resolved?" gate: unresolved names become a reported failure;
   - "Verify applied": every intended label id must be on the message that Gmail returns, otherwise a failure is reported;
   - provider result `gmail <id> labels … inbox-kept`;
   - INBOX is never removed. No routing rule in Mindora asks for archiving, and the payload's `remove` list is always empty.
3. Mirror to the owner's existing top-level labels: a Work or Personal classification also gets the existing Work or
   Personal label. These labels are never created and never removed, and `MIRROR = []` turns this off. This interprets
   "label:work should show work mail". **The owner should confirm it.**
4. A read-only verification workflow (13) was added, inactive, and run only through the CLI.
5. One controlled batch (20 actions) ran through the CLI. The verification showed 20 of 20 carried all intended labels
   and kept INBOX. After that, workflows 07 Gmail, 08 Drafts and 02 Historical were activated (see the activation section
   of N8N_PROJECT_COMPLETION_REPORT).
6. The backlog drained on the 2-minute schedule, 20 actions per run, at about 15 s per run, with 0 failures caused by
   the workflow.

## 4. Before and after

| Measure | Before | After |
|---|---|---|
| Actions done / failed / pending | 0 / 0 / 664 | 668 / 1 / 0 (new mail added 5 more) |
| Messages read back with every intended label | n/a | **668 of 668** existing messages; 0 mismatches |
| `label:work` | 0 | **16** |
| `label:mindora-work-project-updates` / `-meetings` | 0 / 0 | 12 / 4 |
| Top-level Work label total | 0 | 16 (mirror expected 16, present 16) |
| Personal label | 0 | 0 (Mindora classified no message as Personal) |
| Mindora labels | 0 | 32 including parents. Largest: Reference/Newsletters 319, Job Applications 137 across 4 sub-labels, Spam 78, Reply Needed 116, Security Review 75 |
| Sampled messages in INBOX before → still in INBOX | 61 | 61 |
| Verified messages that left the Inbox | n/a | 0 |

The single failed action is for a message that no longer exists: the read-back API answers 404. It was retried 8 times
and left as `failed`, never `done`. It was not investigated further, because deleting mail is outside this scope.

## 5. Historical correction and reconciliation

- Historical import (02) re-run, meant as an idempotency check: **inconclusive**. The listing failed, so nothing was
  re-delivered. Idempotency of email delivery rests on Mindora's per-message identity and on earlier deployment runs,
  not on this run.
- During that re-run, Gmail's per-user per-minute quota answered 403. n8n reports this as "Forbidden - perhaps check your
  credentials?", but it was not an authentication problem. The listing node continued on error **and** emitted an empty
  item. The "no new mail" branch then advanced the checkpoint. **This defect was fixed** with a guard in the Stamp node of
  02, 03, 04 and 05: if the list node's error output carried an item, stop.
  - It is reproduced and tested in `workflows/reliability/error-path-checkpoint-guard.json`, with a static test over every
    export.
  - It was published to 02 and 03, and the live instance was restarted.
  - The first monitor run afterwards was `ok`, with the checkpoint advanced.
- No message was lost. The monitor's window is "checkpoint minus 2 days", which covers the skipped window.
- Reconciliation (11) runs daily over 7 days. Its schedule runs at 08:00 UTC (16:00 Manila) because `GENERIC_TIMEZONE` is
  unset. This is a recommendation, not changed.

## 6. Outlook: DEFERRED

- n8n has no Outlook credential, and Mindora's `outlook-work` account is disabled. n8n refuses to publish a workflow whose
  provider node has no credential.
- The existing design for Outlook uses **categories only** (`Mindora - <Category> - <Sub>`, merged with the existing
  categories). It has no folder moves. Because no rule names a folder, no folder move was added.
- **Deferred by the owner on 2026-12-14:** there is no company mailbox yet. No credential was requested, no Outlook workflow was changed or activated, and no Outlook import ran.
- To enable it later: the owner signs in to an Outlook OAuth2 credential in the n8n editor, and the Mindora account is enabled.
  Then repeat steps 5 and 6 of section 3 for `MindoraLbl6b82b7`, `MindoraHis6b82b7` and `MindoraMon6b82b7`.

## 7. Safety record

- No send, reply, delete, trash or archive operation exists in any workflow (static scan). No INBOX removal occurred.
- Mailbox changes were limited to adding Mindora labels and the mirror labels to messages Mindora classified.
- Verification reads used `format=minimal` with `fields=id,threadId,labelIds`, so no content entered execution logs.
- A bulk read-back of 669 messages in one run exceeded the per-minute quota. It was repeated at 120 messages per run.
