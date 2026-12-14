# Enterprise governance

How a self-hosted n8n deployment like this one would be governed in an organisation, what the Community edition used
here can and cannot do, and the controls this repository implements anyway. Feature availability is taken from n8n's
[Community edition features](https://docs.n8n.io/hosting/community-edition-features) page (read December 2026), which
lists SSO, Git version control, environments, external secrets, custom variables and log streaming as not included.
n8n's own pages disagree on which paid tier gets log streaming, so check the [plans page](https://n8n.io/plans) before
relying on a tier boundary.

## Edition boundaries (from n8n documentation, not tested here)

| Capability | Community (self-hosted, free) | Paid editions |
|---|---|---|
| Workflows, credentials, CLI, REST API, error workflows | yes | yes |
| SSO (SAML), LDAP | no | yes |
| Git-based version control and environments | no | yes |
| External secrets stores | no | yes |
| Custom variables | no | yes |
| Log streaming | no | yes (tier varies by page) |
| Security report | `n8n audit` CLI | same |

Only the Community column was used. Nothing here depends on a paid feature.

## Controls implemented without paid features

| Control | How |
|---|---|
| Change management | Workflows are code: generators (`workflows/build-workflows.js`, `workflows/calendar-ingestion/build-calendar.js`) produce the JSON. Changes go through review in git; `tests/static.test.js` blocks forbidden operations. |
| Least privilege | The calendar uses a read-only scope (`calendar.readonly`) with a generic OAuth2 credential. Mail routing only adds labels. |
| Separation of duties (AI) | The AI demo cannot act on its own: a recommendation waits for a human decision file, and only approved items reach the (simulated) action. |
| Forbidden operations | Static test: no send, reply, delete, trash, archive, DELETE method or INBOX removal; calendar only GET. |
| Secrets | Credentials live only in n8n's encrypted store; the encryption key is a per-machine file outside the repo (production used a DPAPI-protected copy). Templates carry placeholder credential ids. |
| Data minimisation | Calendar workflows save no execution data. Private and confidential events are redacted before delivery. An opt-out marker excludes events entirely. |
| Auditability | Every delivery returns an outcome (`created`, `revised`, `duplicate`, `unchanged`), every label action records a provider result, and the AI flow writes an audit file per decision. |
| Backup and recovery | `scripts/backup.ps1` takes a consistent SQLite copy (`VACUUM INTO`) plus the workflow exports; production used an online `.backup` with integrity check before every change. |
| Environment isolation | Demo instance uses its own user folder, ports, key and a file-access allowlist (`N8N_RESTRICT_FILE_ACCESS_TO`); `N8N_BLOCK_ENV_ACCESS_IN_NODE=true`. |

## Recommendations for a real organisation (not implemented)

1. Use an edition with SSO and source control, or keep the workflow-as-code approach with a CI job that imports to a
   staging instance and runs the e2e suite before publishing.
2. Run n8n in queue mode (Redis plus workers) with Postgres instead of SQLite once more than one person depends on it.
3. Send logs to a central store and alert on workflow failure rates and on checkpoint age, not only on errors.
4. Review OAuth scopes quarterly. The production Gmail credential used a broader scope than label routing needs;
   `gmail.modify` is enough.
5. Set `GENERIC_TIMEZONE` explicitly. Without it, schedules run in America/New_York.
6. Keep a written data-processing note: what each workflow reads, what it stores, retention for execution data.
