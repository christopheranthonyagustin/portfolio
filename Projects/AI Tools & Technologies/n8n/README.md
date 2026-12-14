# n8n orchestration: email routing, calendar ingestion, reliability and AI-with-approval

A self-contained portfolio project about running n8n 2.x as the integration layer for a private knowledge system.
It comes from a real deployment, in which n8n moves Gmail and Google Calendar into a local RAG application and applies
the application's classification back to the mailbox. Everything here runs on synthetic data, against a mock of the Google and intake APIs,
with real n8n executions.

## Status of the case study

| Integration | State |
|---|---|
| Gmail ingestion and label routing | Production active, verified in the mailbox |
| Gmail reply triage and suggested drafts | Production active: a reply decision per conversation; drafts only where a reply is expected, verified in Gmail, never sent |
| Google Calendar ingestion | Production active (read-only, incremental every 15 min) |
| Outlook | Deferred: workflows exist but have never run; no credential |

## What is in it

| Area | Workflows | What it shows |
|---|---|---|
| Email routing | `workflows/email-routing/` | Label actions resolved to Gmail label ids, parents created first, every change read back before it is reported as done, Inbox never removed. `exports/` holds the sanitized production workflows (13). |
| Reply triage | `workflows/email-triage/` | Reply decision kept separate from classification (7 outcomes), conversation context, selective knowledge search, verified drafts in the conversation, idempotent, owner edits respected. See `docs/EMAIL_TRIAGE.md`. |
| Calendar ingestion | `workflows/calendar-ingestion/` | Read-only Google Calendar sync: bounded first import, sync tokens, 410 recovery, pagination, recurrence exceptions, cancellations as revisions, redaction of private events, no execution data saved. |
| Orchestration | `workflows/orchestration/` | Parent fans out to a published sub-workflow and matches every correlation id. |
| Reliability | `workflows/reliability/` | Retry with backoff, idempotent delivery, and the checkpoint guard for errored listings. |
| Error handling | `workflows/error-handling/` | Error workflow that records only metadata. |
| AI automation | `workflows/ai-automation/` | Request → rules classification → model analysis → validated recommendation → human approval → simulated action → audit. |

Docs: [ARCHITECTURE](docs/ARCHITECTURE.md) · [ORCHESTRATION](docs/ORCHESTRATION.md) · [RELIABILITY](docs/RELIABILITY.md) ·
[SECURITY](docs/SECURITY.md) · [EMAIL_ROUTING](docs/EMAIL_ROUTING.md) · [GOOGLE_CALENDAR_INGESTION](docs/GOOGLE_CALENDAR_INGESTION.md) ·
[OBSERVABILITY](docs/OBSERVABILITY.md) · [ENTERPRISE_GOVERNANCE](docs/ENTERPRISE_GOVERNANCE.md) ·
[TECHNOLOGY_COMPARISON](docs/TECHNOLOGY_COMPARISON.md) · [LIMITATIONS](docs/LIMITATIONS.md)

A Claude Code skill for this kind of work is in [.claude/skills/n8n-orchestration/SKILL.md](.claude/skills/n8n-orchestration/SKILL.md).

## Run it

Requirements: Windows with PowerShell 5.1 or 7, Node.js 22.13 or newer. Nothing else is needed: n8n is installed into
`.runtime/` unless you point `N8N_HOME` at an existing n8n program folder.

```powershell
.\scripts\setup.ps1      # installs n8n 2.50.9 into .runtime\n8n-app (or reuses $env:N8N_HOME), builds and renders workflows
.\scripts\test.ps1       # static checks, then end-to-end runs with the n8n CLI against the mock stack
.\scripts\start.ps1 -N8n # optional: the mock stack plus an n8n editor on http://127.0.0.1:5693
.\scripts\stop.ps1
.\scripts\backup.ps1     # consistent copy of the demo instance's database and workflow exports
```

The demo instance has its own user folder, encryption key, ports (5693, 5694, mock 47990) and file-access allowlist, all
under `.runtime/`, so it never touches another n8n installation.

## Results

Latest local run (Windows 11, Node 24.18, n8n 2.50.9): static 8/8, end-to-end 8/8. See [reports/](reports/).
Production results from the deployment this was derived from (counts only, no mailbox content) are in
[reports/production-evidence.md](reports/production-evidence.md).

## Ground rules the workflows follow

- Nothing sends, deletes, trashes or archives mail; nothing writes to a calendar. A static test enforces it.
- A successful API call is not proof: mailbox changes are read back.
- A failed read never advances a checkpoint.
- Every delivery is idempotent; history is kept as revisions.
- No real credentials, tokens or personal data in the repository.

## License

MIT, see [LICENSE](LICENSE).
