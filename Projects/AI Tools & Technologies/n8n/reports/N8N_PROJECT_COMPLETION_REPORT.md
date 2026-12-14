# n8n project completion report

Date: 2026-12-14, final acceptance update. Scope: the owner's master execution prompt for n8n, revised by the owner the
same day:
- Gmail is accepted and in production;
- Google Calendar is authorised to be implemented and activated;
- Outlook is deferred.

## Status by area

| Area | Implemented and tested | Production active | Deferred | Not tested |
|---|---|---|---|---|
| Gmail ingestion (02 historical, 03 monitor, 06 pipeline, 10 retry, 11 reconciliation, 12 monitoring) | yes | **yes** | | |
| Gmail label routing (07 Gmail): nested Mindora labels, plus the owner's top-level Work and Personal labels (confirmed intentional by the owner) | yes, verified in the mailbox | **yes** | | |
| Gmail reply triage and suggested drafts (08, never sent) | yes (24 unit cases, end-to-end, production dry and live run) | **yes**, every 10 min | | `UNCERTAIN`, edited and deleted drafts in production (none yet) |
| Checkpoint guard against errored listings (02 to 05) | yes (tests and live) | **yes** (02, 03) | | |
| Google Calendar ingestion (`MindoraGCalIngst`) | yes (12 synthetic cases, 3 portfolio cases, production import) | **yes**, every 15 min | | real updates, cancellations of imported events and recurring exceptions (none have occurred yet) |
| Outlook (04, 05, 07 Outlook) | definitions kept, with the guard | no | **DEFERRED: no company mailbox yet** | everything Outlook |
| Portfolio project | yes: static 8/8, e2e 8/8, clean copy | n/a | | live LLM path, error-workflow trigger |

## Gmail production status

- Sync: `ok`, health `OK` at every check. The last check before this report was 2026-12-14 22:17 UTC.
- Label actions: 689 done, 1 failed. The failure is the known message that no longer exists, and it was never marked
  done. 0 pending.
- First verification: 668 of 668 messages read back with every intended label. `label:work` returns 16. 0 messages left
  the Inbox.
- Regression watch since the fix:
  - 0 failed n8n executions in any Gmail workflow;
  - no quota 403 recurred;
  - the guard has not had to fire.

  Missed mail: the monitor's 2-day overlap and the daily 7-day reconciliation keep working. Duplicates: Mindora identity
  per message; 0 duplicate notes seen.
- The Gmail implementation was not changed after the owner accepted it.

## Google Calendar synchronization results

| Measure | Count |
|---|---|
| Discovered (30 days back, 30 days ahead) | 12 |
| Imported | 9 |
| Updated | 0 |
| Skipped | 3, all cancelled before the first import |
| Failed | 0 |
| Redacted as private | 1 |
| Re-import without a checkpoint | 9 duplicates, 0 new |
| Incremental runs | 0 changes, token advanced |

Credential: granted scope is exactly `calendar.readonly`. No event was created, edited or deleted.
Details: N8N_GOOGLE_CALENDAR_INGESTION_REPORT.

## Mindora retrieval verification

Searched through Mindora's live search tool:
- "calendar events this month": 7 of 7 results were calendar notes;
- "meetings on my Google Calendar": 3 of 8;
- "what is on my schedule next week": 0 of 6.

The last result is a finding for Mindora's retrieval: relative-date questions are not linked to calendar notes. It is
not fixed here.

## Test results

| Suite | Result |
|---|---|
| Portfolio static | 8 of 8 |
| Portfolio end-to-end (real n8n CLI against the mocks) | 8 of 8, in both the working copy and a clean copy |
| Calendar synthetic acceptance on dev Mindora | 12 of 12 (re-run 2026-12-14 22:16 to 22:21 UTC) |
| Production Gmail verification (read-only) | 668 of 668 |
| Production calendar validation | import, deduplication, incremental, provenance, redaction, retrieval: pass |

## Changes made to production (all reversible)

1. Workflow 07 Gmail replaced and activated. Workflows 02 and 08 activated. Saving of successful executions turned off
   for 02, 03 and 06.
2. Checkpoint guard added to 02, 03, 04 and 05.
3. Gmail labels added. Nothing was removed, archived, sent or deleted.
4. Calendar: `MindoraGCalIngst` imported and published. Two inactive read-only probe workflows added. The spool folder
   `calendar` was created. 9 notes were written by Mindora under `Knowledge/Evidence/External/gcal-personal/`; these are
   vault data and are never committed.
5. Backup before the first change: `D:\tools\n8n-backups\pre-routing-fix-20261214-133527\`. Rollback for the calendar:
   unpublish `MindoraGCalIngst`. The records stay as history.

## Outlook: deferred

The owner has no company email account yet. Per the owner's instruction:
- no credential was requested;
- no Outlook authentication was attempted;
- no Outlook workflow was modified or activated after the deferral;
- no import or monitoring ran.

The definitions are preserved. The shared pipeline (06), the retry spool (10), reconciliation (11) and Mindora's email
API are provider-neutral, so enabling Outlook later needs a credential, the Mindora account switch, one controlled
batch and a publish. It needs no redesign.

## Open recommendations (not implemented)

1. Monitor expected-active workflows and checkpoint age.
2. Set `GENERIC_TIMEZONE=Asia/Manila`.
3. Narrow the Gmail scope.
4. Add n8n execution ids to Mindora metadata.
5. Archive the obsolete prototype workflow.
6. Regenerate the backup checksums.
7. Map relative-date questions to calendar notes in Mindora.

The next roadmap technology was not started.
