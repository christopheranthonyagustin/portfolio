# n8n security and governance assessment

Date: 2026-12-14. Subject: the live Mindora n8n instance (2.50.9 Community) and this repository. The full control
table is in [docs/SECURITY.md](../docs/SECURITY.md); governance is in
[docs/ENTERPRISE_GOVERNANCE.md](../docs/ENTERPRISE_GOVERNANCE.md).

## Verified facts

- Loopback only (127.0.0.1:5678). No public webhooks.
- The encryption key is DPAPI-protected on disk, and n8n's plain-text copy is removed after a verified start (confirmed
  again at this session's restarts).
- `N8N_BLOCK_ENV_ACCESS_IN_NODE=true`. File access is restricted to the spool folder.
- n8n's built-in Gmail OAuth2 credential requests `https://mail.google.com/` (full mailbox access, including permanent
  deletion) plus `gmail.modify`, `gmail.compose`, `gmail.labels` and two add-on scopes. This was read from the installed
  credential definition. The routing needs only `gmail.modify`.
- No workflow contains a send, reply, delete, trash, archive or INBOX-removal operation. A static scan covers the 13
  exported workflows and the portfolio templates. Workflow 08 creates drafts only.
- Execution data: until this session, successful runs of 02, 03 and 06 stored full message bodies (about 3.8 GB on day
  one). These are now set to not save successful runs. Pruning is 14 days, so old data ages out.
- No credentials, tokens, message content or calendar data are in the repository. The static test enforces placeholder
  credential ids and the absence of personal e-mail addresses.
- Live identifiers (real credential ids) stay in Mindora's git-ignored `artifacts/` folder.

## Findings

| # | Finding | Severity | Status |
|---|---|---|---|
| S1 | Gmail credential scope is broader than needed (full mail access) | Medium | Open: needs the owner to re-consent with a narrower credential |
| S2 | Message bodies in execution data | Medium | Fixed for new runs; ages out within 14 days |
| S3 | SQLite database and spool files are not encrypted at rest | Low (single-user laptop) | Recommendation: BitLocker |
| S4 | Single owner account, no SSO or RBAC (Community limits) | Low for personal use | Accepted |
| S5 | A 403 quota error is shown as "check your credentials" and was classified as `failed` | Low | Documented; avoid revoking credentials on that message |

## Recommendations

1. Replace the Gmail credential with a generic Google OAuth2 credential scoped to `gmail.modify`, and move the Gmail
   nodes to HTTP Request nodes. The verification workflow already uses that pattern. This needs the owner's consent in
   a browser, and was not done.
2. Calendar ingestion uses a separate credential whose granted scope was verified to be exactly `calendar.readonly` (done).
3. Turn on BitLocker for the data drive if it is not on already (not checked).
4. Keep the static safety scan in the generator's test suite.
