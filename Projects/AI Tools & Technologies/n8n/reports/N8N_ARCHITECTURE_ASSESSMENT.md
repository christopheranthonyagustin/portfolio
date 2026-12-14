# n8n architecture assessment

Date: 2026-12-14. Subject: the 13 Mindora email workflows (12 from the original design plus the new read-only
verification workflow), the prepared calendar workflow, and the obsolete first prototype. The diagram is in
[docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md#1-the-reference-system-case-study-a-personal-knowledge-system-fed-by-n8n).

## 1. Verdict

It is a **coordinated orchestration**, not a set of loose workflows:
- one startup and recovery entry point;
- provider-specific readers that hand off through Execute Workflow to one shared pipeline;
- a durable file spool with a retry workflow;
- a daily reconciliation;
- a monitoring workflow;
- an action queue owned by the application, with leases and result reporting.

Decisions (classification, deduplication, checkpoints for email) live in Mindora. n8n only moves data and applies
actions. That split is the main strength of the design.

## 2. Workflow inventory (verified from the live database, after the changes)

| # | Workflow | Trigger | Active | Role | Findings |
|---|---|---|---|---|---|
| 01 | Startup and Recovery | n8n start, every 10 min | yes | health check, kicks retry and monitor | ok |
| 02 | Gmail historical import (30 d) | manual | yes (published) | one-off backfill | checkpoint-on-error defect, **fixed** |
| 03 | Gmail monitor | every 5 min | yes | incremental read from checkpoint − 2 d | same defect, **fixed**; saved about 1.6 GB of execution data on day one, saving now off |
| 04 | Outlook historical import | manual | no | backfill | DEFERRED (no company mailbox); guard applied |
| 05 | Outlook monitor | every 5 min | no | incremental | DEFERRED; guard applied |
| 06 | Shared pipeline | Execute Workflow | yes | normalize, spool, deliver, delivered marker | about 2 GB of execution data on day one, saving now off |
| 07 G | Gmail labels | every 2 min | yes (**was never active**) | applies label actions | unresolved-label defect, **fixed**; read-back verification added |
| 07 O | Outlook categories | every 2 min | no | applies categories | DEFERRED |
| 08 | Reply triage and suggested drafts (never sent) | every 10 min | yes | reply decision per conversation, flag labels, verified drafts only where a reply is expected | rebuilt 2026-12-14: 181 threads triaged, 4 drafts verified (see N8N_EMAIL_TRIAGE_AND_REPLY_DECISION_ASSESSMENT) |
| 10 | Retry spool | every 5 min, and from 01 | yes | re-posts pending spool files | ok |
| 11 | Reconciliation | daily "03:00" | yes | 7-day re-read through 03 | runs at 08:00 UTC because `GENERIC_TIMEZONE` is unset |
| 12 | Monitoring | every 15 min | yes | status file and status endpoint | ok; reports health, but not checkpoint age |
| 13 | Label verification | manual (CLI) | no | read-only before/after evidence | new |
| 20 | Google Calendar ingestion (`MindoraGCalIngst`) | every 15 min | **yes** | read-only calendar sync to `/v1/records` | production active since 2026-12-14; 9 events imported |
| – | "Mindora - Gmail Email Ingestion" (first prototype) | – | no | obsolete | recommend archiving it in the editor (not done: outside scope) |

## 3. Strengths (verified)

- Idempotent hand-offs everywhere: message identity in Mindora; idempotency keys on records; leases on actions.
- Spool-first delivery: an application outage loses nothing, and retry is a separate workflow.
- Overlapping windows (monitor −2 days, reconciliation 7 days) absorb missed runs.
- Read-only verification is separate from the workflows that change state.

## 4. Weaknesses (verified unless marked)

1. **Activation is not monitored.** A workflow that was never activated went unnoticed for a day. Monitoring checks
   Mindora's health, but not whether every expected workflow is active and has run recently.
2. **Errors can look like "no data".** The listing nodes used `alwaysOutputData` together with
   `continueErrorOutput` (fixed).
3. **Success was not verified.** The label workflow trusted the API answer (fixed).
4. **Execution data volume.** Saving successful executions of the listing and pipeline workflows stored message bodies
   in SQLite: about 3.8 GB on day one (fixed for 02, 03 and 06; pruning still default).
5. **Timezone.** Schedules run in America/New_York.
6. Hypothesis: SQLite plus regular mode is enough for one mailbox at a 5-minute cadence. A second busy mailbox, or the
   calendar at 15 minutes, could push the database writes and the Gmail per-minute quota together. Not measured.

## 5. Recommendations

1. Extend workflow 12 to check expected-active workflows and the age of each checkpoint, and raise ATTENTION on either.
2. Set `GENERIC_TIMEZONE=Asia/Manila` in the start script, and execution pruning (`EXECUTIONS_DATA_MAX_AGE`).
3. Archive the obsolete prototype.
4. Keep generating workflows from code. Add the static checks from this repository (no send, delete or archive; guard
   present; placeholder credentials in exports) to the generator's tests.
5. Move to Postgres and queue mode only if a second high-volume source is added.
