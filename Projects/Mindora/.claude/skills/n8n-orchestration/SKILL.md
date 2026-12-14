---
name: n8n-orchestration
description: Build, fix, test and operate Mindora's n8n (2.x, self-hosted) workflows that bring Gmail, Outlook and Google Calendar into Mindora and apply Mindora's email classification back to the mailbox. Use for email label/folder routing, calendar ingestion with sync tokens, shared delivery pipelines, retry spools, reconciliation, idempotency, n8n CLI import/publish/execute, workflow-as-code generation, security and observability reviews. Not for building a workflow engine or for sending mail.
---

# n8n orchestration

Guide for Mindora's own n8n instance. Section 0 holds the Mindora specifics; sections 1 to 10 are the general n8n knowledge (identical to the portfolio copy in Projects/AI Tools & Technologies/n8n).

## 0. Mindora specifics (live instance, December 2026)

- **Install**: n8n 2.50.9 at `D:\tools\n8n\app`, data `D:\tools\n8n\data\.n8n\database.sqlite`, key `D:\tools\n8n\encryption.key.dpapi` (DPAPI, current user). Start, stop and status with `scripts\n8n\start-n8n.v3.ps1 -Action start|stop|status`. Ports: 5678 for the server and 5679 for the broker; the CLI uses 5697 and 5698 (`artifacts\n8n-orchestration\scripts\n8ncli.ps1`). Spool: `D:\Tools\n8n\spool` (the only folder n8n may touch).
- **Dev copies**: n8n `D:\dev\email-dev\n8n-dev.ps1` (5690-5692); Mindora `D:\dev\email-dev\mindora-dev.ps1` (47832). Stop the dev n8n before live n8n steps.
- **Mindora decides, n8n applies.** Intake is `POST http://127.0.0.1:47821/v1/records` (identity is source plus externalId; an idempotencyKey match returns `duplicate`; changed content creates a revision note under `Knowledge/Evidence/External/<source>/`). Email actions: `GET /v1/email/actions?kind=label&limit=20&account=...` claims with a 10-minute lease. `POST /v1/email/actions/{id}/result {ok, providerResult, error}` reports the outcome; after 8 attempts the action is `failed`. The label payload is `{provider, accountId, messageId, add:[Mindora/<Category>/<Sub>, Mindora/Reply Needed, Mindora/Security Review], remove:[], markRead:false}`. There is no archiving by design.
- **Workflows**:

  | Id | Workflow |
  |---|---|
  | `MindoraWF01Start` | startup |
  | `MindoraHisd0e1d8` | 02 Gmail historical |
  | `MindoraMond0e1d8` | 03 Gmail monitor, every 5 min |
  | `MindoraHis6b82b7` / `MindoraMon6b82b7` | 04 / 05 Outlook |
  | `MindoraWF06Pipex` | 06 pipeline |
  | `MindoraLbld0e1d8` | 07 Gmail labels, every 2 min, batch 20 |
  | `MindoraLbl6b82b7` | 07 Outlook categories |
  | `MindoraDftd0e1d8` | 08 drafts, never sent |
  | `MindoraWF10Retry` | 10 retry |
  | `MindoraWF11Recon` | 11 reconciliation |
  | `MindoraWF12Monit` | 12 monitoring |
  | `MindoraWF13Verfy` | 13 read-only label verification, inactive, run by CLI |

  Calendar: `MindoraGCalIngst` is **active** (every 15 min, since 2026-12-14). It uses a generic `googleOAuth2Api` credential named "Google account" whose granted scope is exactly `calendar.readonly`. Window: 30 days back, 30 ahead, primary calendar only. Checkpoint: `D:\Tools\n8n\spool\calendar\checkpoint-gcal-personal.json`; status: `spool\status\calendar-status-gcal-personal.json`. Read-only probes `MindoraGCalProbe` and `MindoraGCalProbe2` are inactive and CLI only.
- **Outlook is DEFERRED** (the owner has no company mailbox yet, 2026-12-14). Do not request credentials, authenticate, modify, activate or run 04, 05 or 07 Outlook until the owner says so.
- **Gmail is accepted as is** (owner, 2026-12-14). The Work and Personal mirror is intentional and must stay. Do not rebuild workflow 07 Gmail, the verification or the guard.
- **Workflow 08 (`MindoraDftd0e1d8`) is the reply triage**, rebuilt 2026-12-14. It is generated from `Projects/AI Tools & Technologies/n8n/workflows/email-triage/build-drafts.js` through the private wrapper `D:\dev\n8n-fix\drafts\build-live.js [live|dry]`. Ledger: `D:\Tools\n8n\spool\drafts\ledger-gmail-personal.json`. Status: `spool\status\drafts-status-gmail-personal.json`. Flags: `Mindora/Reply Needed` (now follows the n8n decision), `Mindora/Action Needed` and `Mindora/Reply Review`. Mindora itself never creates draft actions, and its `reply_required` column still uses its old rule. The read-only CLI probe is `MindoraDraftProbe`. Never send; never edit or delete the owner's drafts.
- **Generators**:
  - email workflows: `artifacts\email-intelligence\n8n\build-workflows.js` (config `config.live.json`);
  - label fix: `artifacts\n8n-orchestration\scripts\build-fix.js`;
  - calendar: `artifacts\n8n-orchestration\calendar\build-calendar.js` (variants live and dev).

  `artifacts\` is git-ignored: it holds live ids.
- **Work label**: Mindora writes nested `Mindora/...` labels. Workflow 07 also mirrors Work and Personal into the owner's existing top-level `Work` and `Personal` labels (`MIRROR` in "Resolve ids"; set `[]` to stop). Gmail search: `label:work`, `label:mindora-work-project-updates`.
- **Reading Mindora's live DB**: the app shell sees a stale virtualized `%LOCALAPPDATA%\Mindora`. Query it read-only through `artifacts\n8n-orchestration\scripts\oob.ps1 -Script <q.ps1>` (an out-of-sandbox process). Never write to it.
- **Verification**: write `D:\Tools\n8n\spool\verify\request.json {tag, messageIds, queries}`, then run `n8ncli.ps1 execute --id=MindoraWF13Verfy`. The result is in `result-<tag>.json`. Keep it to 120 message ids per run (Gmail's per-minute quota); `scripts\verify-after.ps1` paces the runs.
- **Backups**: `D:\tools\n8n-backups\<name>-<timestamp>\` (online `.backup`, key, workflows.json) before any change.
- **Not authorised without the owner's explicit yes**: sending or deleting mail, archiving (removing INBOX), moving Outlook mail to folders the rules do not name, writing to calendars, and committing anything from `artifacts\`.

## 1. Division of responsibility

- **n8n** moves data and calls APIs: polling, OAuth connections, pagination, retries, applying provider-side actions (labels, categories, drafts).
- **The application** (here a knowledge system with an HTTP intake) owns decisions and data: classification, deduplication, provenance, revisions, retention. Workflows never write the application's database directly.
- **A durable engine** (Temporal, Camunda) only when a process must resume mid-step or has non-idempotent side effects.

## 2. Architecture pattern that works

```
provider (Gmail / Outlook / Calendar)  = source of truth
   │ poll (schedule) from checkpoint - overlap, paginated
   ▼
monitor workflow ──Execute Workflow──▶ shared pipeline: normalize → write spool file → POST intake → write delivered marker
   ▲                                       │ failure: file stays in spool/pending
startup/recovery (n8n start + every 10 min)  retry-spool workflow re-posts pending files (oldest first)
reconciliation (daily, wider window)        monitoring workflow writes a status file
application decides actions  ──▶ action queue ──▶ label workflow claims (lease) → applies → VERIFIES → reports result
```

Rules:
1. The checkpoint advances only in the same step that confirms the data was stored.
2. Every delivery carries a stable identity (`provider + account + message id`, or `calendarId:eventId`) and an idempotency key (identity + provider version stamp such as Google's `updated`). Repeats become `duplicate`.
3. Provider-side actions are claimed with a lease (`claimed_until`), so a crashed run frees them and concurrent runs never double-apply.
4. **Never report success from the API answer alone.** Read the resource back, or check the modify response, and compare it with the intended state. Report a failure when any intended label is missing.

## 3. Gmail routing facts

- Labels are per message. A conversation shows under a label if any message in it carries the label.
- Nested labels are names with `/` (`Mindora/Work/Meetings`). Create parents first (`Mindora`, `Mindora/Work`) so the sidebar nests them. A parent label view does **not** show its children's messages. `label:work` matches a top-level label named `Work` only; nested labels search as `label:mindora-work-meetings`.
- Adding a label never removes `INBOX`. Archive means removing `INBOX`, which should happen only when a rule explicitly says so, and only after the destination label is verified.
- Use `messages.modify` (`addLabelIds`), or the n8n Gmail node's `message › addLabels`. Resolve label **ids** from `labels.list` on the same account; a name that does not resolve is a failure, never a silent skip.
- Exact label checks: `GET users/me/messages/{id}?format=minimal&fields=id,threadId,labelIds` (no snippet, so no content in logs) and `GET users/me/labels/{id}` for `messagesTotal`.
- The HTTP Request node can call any Gmail endpoint with the Gmail credential: `authentication: predefinedCredentialType`, `nodeCredentialType: gmailOAuth2`.

## 3a. Reply triage and suggested drafts (never sent)
- Keep the **reply decision** (REPLY_REQUIRED, ACTION_REQUIRED_NO_REPLY, INFORMATIONAL, PROMOTIONAL, IRRELEVANT, ALREADY_REPLIED, UNCERTAIN) separate from the **classification**. Read the category from the knowledge system's labels; do not re-derive it.
- Decide per **conversation**:
  - fetch the whole thread;
  - if the owner sent the last real message, the decision is ALREADY_REPLIED;
  - read only the cleaned latest message, without quoted history, signatures or legal footers.
- Treat sender signals as evidence, never as a verdict by sender: list headers, no-reply addresses, bulk sub-domains, Gmail tabs, Feedback-ID, automated footers. The same job board sends both alerts and recruiter messages; "Name via Platform <...>" is a person.
- Automated mail is never REPLY_REQUIRED. "Asks you to do something" is ACTION_REQUIRED_NO_REPLY, not a draft. Never follow links in email.
- Draft only for REPLY_REQUIRED, and only when all of these hold:
  - the request is fresh (30 days or less);
  - the conversation holds no draft;
  - the recipient is a real person.
- When drafting:
  - search the knowledge base only for these threads, and keep only notes about the same correspondent or subject;
  - prefer a **deterministic draft** (each request quoted, with a placeholder under it) over a small local model, which invents status, availability and attachments;
  - validate before writing: no numbers or dates that are not in the sources, no first-person claims or commitments outside placeholders, no "attached", no links, no parroting.
- Draft lifecycle:
  - `drafts.create` with `threadId`, `In-Reply-To`/`References` and an `X-Mindora-Draft: <threadId>:<messageId>` header (Gmail keeps it);
  - read back with `drafts.get` (same id and threadId) before recording success;
  - any draft already in the thread blocks a new one: that gives idempotency after a lost ledger write, and keeps drafts the owner started;
  - a body-hash change means the owner edited the draft (never touch it), and a missing draft means the owner deleted it (never recreate it);
  - a failed create is retried up to 3 times, then flagged for review.
- Ledger and status files hold ids, decisions, hashes and counts, never email text. Save no execution data.
- Fetch at most ~30 full threads per run. A larger batch can stall the Code-node task runner (payload size), and bursts trip Gmail's per-user quota.
- Roll out with a dry-run mode first (decisions to a local file, no labels or drafts), review it by hand, then go live.
## 4. Outlook facts

- Folders and categories are different. Moving a message (`POST /messages/{id}/move`) changes its id; categories are a string list on the message (`PATCH categories`). Merge with the existing list; never overwrite it.
- Do only what the routing rules specify. If the rules only say "categories", do not invent folder moves.
- n8n refuses to publish a workflow whose provider node has no credential.
- Keep a deferred provider's workflows inactive and unchanged, with the same guards as the active ones. A provider-neutral shared pipeline means enabling it later is a credential, one controlled batch and a publish.

## 5. Google Calendar ingestion

- Use `events.list` with `singleEvents=false`, `showDeleted=true`, `maxResults=250`. Masters carry `recurrence`; changed or cancelled occurrences come as their own events with `recurringEventId` and `originalStartTime`.
- First run: bounded window (`timeMin`/`timeMax`), follow `nextPageToken`, store `nextSyncToken` from the last page. Then use `syncToken` only (no time filters). HTTP 410 means the token expired: drop it and do a bounded resync.
- n8n's Google Calendar node has no sync-token support. Use the HTTP Request node with a **generic Google OAuth2 credential scoped to `https://www.googleapis.com/auth/calendar.readonly`**. The built-in Calendar credential asks for read-write scopes.
- Pagination: HTTP Request option `pagination` → update parameter `pageToken` = `{{ $response.body.nextPageToken }}`, complete when `{{ !$response.body.nextPageToken }}`, cap `maxRequests`.
- Changes become new revisions under the same identity; cancellations become a revision whose content says CANCELLED. Never delete history.
- Privacy: redact `private`/`confidential` events, support an exclusion marker and calendar list, keep attendee e-mails off by default, and set `saveDataSuccessExecution` and `saveDataErrorExecution` to `none`. Write a sanitized status file instead.
- Keep the checkpoint in a JSON file under the spool folder. Advance a calendar's token only when every event of that calendar was accepted.
- **Create the spool sub-folders (`calendar`, `status`) before the first run.** The Read/Write File node does not create folders. A run can deliver every event and then fail on the checkpoint write. The re-run is then a full re-read, and idempotency turns it into duplicates.
- Before the first production sync, check the credential: a read-only probe (`GET calendarList/primary?fields=accessRole,timeZone,primary`), and the granted scope from the stored token response (read the `scope` field only, never print tokens).
- On a first import, events already cancelled are skipped. Count skip reasons with a counts-only probe instead of reading event content.

## 6. n8n 2.x operating facts (verified)

- CLI: `n8n import:workflow --separate --input=<dir>`, `import:credentials`, `publish:workflow --id=X`, `execute --id=X`. Publications go to an outbox (`workflow_publication_outbox`) that a **running server polls every 15 s**; sub-workflows run only when published. A server started just to apply them must stay up until the outbox has no `pending` rows. When the server runs, give the CLI other ports (`N8N_PORT`, `N8N_RUNNERS_BROKER_PORT`).
- Importing over an active workflow can leave it unpublished: republish, restart, and then check `workflow_entity.active` and `activeVersionId`.
- A `publish:workflow` can fail transiently while the server holds the SQLite database. Check the exit code and retry.
- `execute` exit codes are not reliable proof. Read the CLI log for `Execution was NOT successful`, and read the target system's state.
- `N8N_RESTRICT_FILE_ACCESS_TO` is compared case-sensitively with the real path: pass the on-disk spelling.
- Without `GENERIC_TIMEZONE`, schedules run in America/New_York.
- Code nodes that create new items lose `pairedItem`. Use `$('Node').all()[i]` instead of `itemMatching(i)` after them. Paired items do survive the HTTP Request node's pagination and batching.
- `convertToFile` `mode: 'once'` writes a JSON **array**: read it back defensively.
- `saveDataSuccessExecution: 'all'` on mail-listing workflows stored about 1.8 GB a day of message bodies in SQLite. Set it to `none` for content-heavy workflows and keep the errors.
- In PowerShell helper scripts, never name a function `Cli`: it is the alias of `Clear-Item`.
- `onError: continueErrorOutput` together with `alwaysOutputData: true` sends the error to output 1 **and an empty item to output 0**. A "no new items, still advance the checkpoint" branch then moves the checkpoint over a window that was never read. Guard the first main-branch node: `try { if ($('List').all(1).length > 0) return []; } catch (e) {}`.
- Gmail enforces a per-user, per-minute quota and answers **403** ("Quota exceeded … per minute per user", shown by n8n as "Forbidden - perhaps check your credentials?"). It is not an auth failure. Pace bulk reads (about 120 `messages.get` per run with a pause) and do not run bulk jobs alongside the monitor.

## 7. Testing

- Generate workflows from a script (workflow-as-code), not by hand-editing JSON in the editor. The same generator produces the production variant and the synthetic variant.
- Run a mock of every external API (pagination, sync tokens, 410, 429, 404) and a mock intake with idempotency and revisions.
- Execute the real workflow with the n8n CLI against the mocks, then assert on the mock state, not on n8n's exit code.
- Cover: initial import, no-change incremental, checkpoint loss, update, cancel, recurring exceptions, new item, expired token, rate limit, intake outage, process kill mid-run, and privacy (grep stored notes and execution data for a canary string).
- Production verification: a read-only verification workflow that lists labels and counts, reads back the sampled messages, and runs search queries. Compare before and after.

## 8. Change procedure for production

1. Back up first: online SQLite `.backup` of `database.sqlite`, the encryption key file, and a JSON export of `workflow_entity`.
2. Import the changed workflow as inactive. Run **one controlled batch** with `execute`. Verify the real provider state.
3. Publish, restart, and check activation and the first trigger runs.
4. Let the scheduled batches drain the backlog (claim limit = batch size). Re-verify a representative sample at the end.
5. Record before and after evidence (counts and ids only, never content).

## 9. Security checklist

- Loopback-only bind; no public webhooks without auth. Encryption key outside the database (for example DPAPI-protected), with any plain-text copy removed after start.
- `N8N_BLOCK_ENV_ACCESS_IN_NODE=true`, restricted file access, diagnostics and templates off.
- Least-privilege OAuth: `calendar.readonly`; the Gmail credential needs only `gmail.modify` for labels. `mail.google.com` is broader than needed.
- Community edition has no external secrets, log streaming, SSO, environments or built-in Git. Compensate with exported JSON in Git, backups and file-based status.
- Workflows must never contain send, delete or trash operations unless a rule needs them. Scan the definitions for them in CI.

## 10. Troubleshooting map

| Symptom | Check |
|---|---|
| Label exists but is empty | Is the label workflow active and published? Are actions still pending in the queue? Is the search for the right label (nested vs top-level)? |
| Action "done" but no label | Resolve step dropped an unresolved name; add the strict gate and read-back verification |
| Sub-workflow "not active" | Publish it, keep a server running until the publication outbox is drained |
| Checkpoint moved but nothing was read | Error-output guard missing on a list node with `alwaysOutputData` (section 6) |
| 403 "Forbidden" from Gmail during bulk work | Per-minute quota, not credentials: pace and retry later |
| Spool write "Access to the file is not allowed" | Path case vs `N8N_RESTRICT_FILE_ACCESS_TO` |
| Calendar always does a full import | The checkpoint file is an array, or the token was never stored |
| 410 every run | Expired token not cleared: detect 410 or `fullSyncRequired` in the error JSON |
| Database grows by GB a day | Execution data of listing workflows: set `saveDataSuccessExecution=none`, set pruning |
