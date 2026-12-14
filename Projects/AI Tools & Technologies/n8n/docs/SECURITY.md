# Security

What was checked on the installed n8n 2.50.9 Community edition and what the portfolio defaults to. "Verified" means it was looked up in the installation; "documented" means vendor documentation.

| Area | Finding | Status |
|---|---|---|
| Credential encryption | Credentials are AES-encrypted in the database with `N8N_ENCRYPTION_KEY`. The case study keeps the key DPAPI-encrypted on disk, passes it through the environment at start, and removes n8n's plain-text copy after a verified start. | Verified |
| Key availability to workflows | `N8N_BLOCK_ENV_ACCESS_IN_NODE=true`: Code nodes cannot read `process.env` | Verified (start script) |
| OAuth permissions | The Gmail credential holds the full `https://mail.google.com/` scope. Labels need only `gmail.modify` (or `gmail.labels` plus `gmail.modify`). Calendar uses a separate generic Google OAuth2 credential limited to `calendar.readonly`. | Recommendation: re-consent Gmail with `gmail.modify` |
| Write safety | Static test: no workflow can send, reply, delete, trash, move or remove `INBOX`. Drafts are created only, never sent. | Verified (test) |
| Secret management | Community has no external secrets vault (Business and Enterprise only). Tokens live only in n8n credentials. The receiver token is imported from a local command, never printed. | Documented limitation |
| Webhook authentication | No production webhooks are exposed; n8n listens on 127.0.0.1 only | Verified |
| Access control | One owner account. RBAC projects, SSO, SAML and LDAP are paid features. | Verified (`user` table, settings) |
| Sensitive execution logs | **Finding:** with `saveDataSuccessExecution=all`, the email monitor and pipeline stored full message bodies, about 3.8 GB over one day (1,219 executions). Fixed for 02, 03 and 06 (`none` on success; errors are still kept). The calendar workflow saves nothing. | Fixed; existing data ages out with pruning (14 days) |
| Data retention | `EXECUTIONS_DATA_PRUNE=true`, `EXECUTIONS_DATA_MAX_AGE=336` h | Verified |
| Network exposure | `N8N_LISTEN_ADDRESS=127.0.0.1`, secure cookie off (plain http on loopback only), diagnostics, version checks and templates off | Verified |
| Encryption at rest | Credentials yes. The SQLite database and spool files are plain on an NTFS disk. Use BitLocker (or the host's disk encryption). | Recommendation |
| Encryption in transit | Provider APIs use HTTPS. n8n to the application is http on loopback. | Acceptable on one host |
| File access | `N8N_RESTRICT_FILE_ACCESS_TO` = spool folder only (case-sensitive real path) | Verified |
| Workflow ownership | All workflows belong to the owner's personal project | Verified |
| Change management | Workflows are generated from scripts in Git. Every production change is preceded by a database, key and definition backup, and verified with a controlled batch. Built-in Git and environments are Enterprise only. | Process |
| Audit trail | n8n: execution history and the event log file `n8nEventLog.log` (audit log streaming is Enterprise). Application: append-only `email_events`, external record revisions. | Verified |

## Portfolio defaults

- Throwaway encryption key in `.runtime/` (git-ignored); loopback ports 5693 and 5694; file access restricted to `.runtime/spool`.
- The mock intake token `portfolio-demo-token` is synthetic and documented.
- No real credential ids in any committed workflow (static test). Production templates use `__PLACEHOLDER__` ids.
- Prompt injection: the AI demo treats request text as data (system prompt), validates the model output against a schema, and never lets the model release an action. Only a recorded human decision does. Synthetic request `REQ-1004` contains an injection attempt and is escalated.

Sources: [n8n Community edition features](https://docs.n8n.io/hosting/community-edition-features/), [n8n plans](https://n8n.io/plans).
