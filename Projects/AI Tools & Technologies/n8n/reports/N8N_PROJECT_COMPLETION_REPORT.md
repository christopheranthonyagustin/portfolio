# n8n project completion report

Date: 2026-12-14. Scope: the owner's master execution prompt for n8n (email routing fix, activation, audit,
assessments, Google Calendar ingestion, skill, portfolio project, reports, GitHub branch).

## Outcome by priority

| # | Item | Status | Evidence |
|---|---|---|---|
| 1 | Fix Gmail classification routing (`label:work` empty) | **Done, verified in the mailbox** | N8N_EMAIL_ROUTING_REMEDIATION_REPORT: 668 of 668 actions verified, `label:work` 16, 0 messages left the Inbox |
| 1 | Outlook folders and categories | **Blocked, NOT TESTED** | No Outlook credential in n8n, and the Mindora account is disabled. The design uses categories only, with no folder rule. |
| 2 | Activate 02 Gmail Historical, 07 Gmail, 08 Drafts | **Done** | Active and published after restart (`workflow_entity.active=1`, `activeVersionId` set); 07 runs every 2 min, 08 every 5 min |
| 2 | Activate 07 Outlook | **Blocked** | n8n refuses to publish without a credential |
| 3 | Architecture audit of the workflows, Mermaid diagram | Done | N8N_ARCHITECTURE_ASSESSMENT, docs/ARCHITECTURE.md |
| 4–13 | Orchestration, reliability, security and governance, CI/CD and backup, observability, performance, AI | Done (assessed); untestable parts marked NOT TESTED | N8N_RESEARCH_, _RELIABILITY_, _SECURITY_ASSESSMENT; docs/* |
| 6 | Google Calendar ingestion | **Synthetic: pass. Production: blocked** (needs a `calendar.readonly` credential created by the owner) | N8N_GOOGLE_CALENDAR_INGESTION_REPORT |
| – | Technology comparison | Done (documented, not benchmarked) | N8N_TECHNOLOGY_COMPARISON |
| 14 | Claude skill `n8n-orchestration` | Done, two copies (Mindora with live specifics; portfolio self-contained) | `.claude/skills/n8n-orchestration/SKILL.md` |
| 15 | Independent portfolio project | Done; clean copy verified | This folder; reports/test-results.md |
| – | Reports (9) and Mindora PROJECT_STATE | Done | `reports/N8N_*.md` |
| – | GitHub branch | Pushed | Branch `claude/project-thread-7zlilx`; see the commit and remote hash in the thread reply |

## Changes made to production (all reversible)

1. Workflow 07 Gmail replaced (generator `build-fix.js`) and activated. Workflow 13 (read-only verification) added,
   inactive.
2. Workflows 02 and 08 activated. Saving of successful executions turned off for 02, 03 and 06.
3. Checkpoint guard added to 02, 03, 04 and 05 (02 and 03 published).
4. Gmail: Mindora labels created (32 including parents), and labels added to 668 messages. Mirror labels added to 16
   messages in the existing Work label. Nothing was removed, archived, sent or deleted.
5. n8n restarted several times (activation, a retry after one transient publish failure, guard). Each time all expected workflows came back
   active.

Backup taken before the first change: `D:\tools\n8n-backups\pre-routing-fix-20261214-133527\`. Its checksum file is
incomplete and should be regenerated. Rollback means restoring the workflow definitions from that backup's
`workflows.json` (import, publish, restart). Labels added to messages would stay; that is harmless and can be undone by
deleting the `Mindora/*` labels in Gmail.

## Verification summary

- Mailbox (read-only): before and after counts, 668 of 668 messages read back, Inbox membership unchanged for every
  checked message.
- Portfolio: static 8 of 8, end-to-end 8 of 8 in the working copy and again in a clean copy (fresh `.runtime`, new key,
  shared n8n program folder through `N8N_HOME`).
- Calendar: 12 of 12 synthetic scenarios against a development copy of the Mindora intake.
- Live: the first monitor run after the guard reported `ok`, and the checkpoint advanced.

## Facts, measurements, hypotheses, recommendations

- **Verified facts and measurements** are in each report, with the check that backs them.
- **Hypotheses** are marked as such. Main ones:
  - delivery "failures" under load were timeouts on stored records;
  - SQLite and regular mode limits would show with more mailboxes.
- **Recommendations (not implemented)**:
  1. monitor expected-active workflows and checkpoint age;
  2. set `GENERIC_TIMEZONE`;
  3. narrow the Gmail scope;
  4. add n8n execution ids to Mindora metadata;
  5. archive the obsolete prototype workflow;
  6. regenerate the backup checksums.

## Owner actions needed

1. Sign in an Outlook OAuth2 credential in n8n (and enable the Mindora `outlook-work` account) to finish the Outlook part.
2. Create a Google OAuth2 credential with `calendar.readonly` (and enable the Calendar API) for the production calendar
   sync.
3. Confirm, or turn off, the mirroring of Work and Personal into the existing top-level labels.

Stopped here as instructed. No other roadmap technology was started.
