# n8n and Mindora integration assessment

Date: 2026-12-14.

## Integration contract (verified from Mindora's code and live behaviour)

| Interface | Direction | Contract |
|---|---|---|
| `GET /v1/email/checkpoint` | n8n → Mindora | Where to read from. Mindora owns the email checkpoint and moves it in the same transaction as an accepted batch. |
| `POST /v1/email/messages` | n8n → Mindora | A normalized batch of 100 or fewer; answer `{accepted, duplicates, rejected}`. Identity is provider + account + message id. |
| `GET /v1/email/actions?kind=…` | Mindora → n8n | Claims label or draft actions with a 10-minute lease |
| `POST /v1/email/actions/{id}/result` | n8n → Mindora | `{ok, providerResult, error}`. Idempotent. After 8 attempts the action is `failed`. |
| `POST /v1/email/status` | n8n → Mindora | Sync health per account |
| `POST /v1/records` | n8n → Mindora | Generic intake for calendar and other sources: identity is source + externalId; idempotency key → `duplicate`; same content → `unchanged`; new content → a revision note linked to the previous one |

Bearer-token authentication on loopback. n8n never writes Mindora's SQLite or Qdrant databases. Mindora decides
(classification, labels, security review, reply-needed), and n8n applies.

## What worked (verified)

- The decision and application split made the routing fix safe. Only n8n changed; Mindora's classification and label
  scheme were untouched.
- Leases and idempotent result reporting allowed the backlog of 664 actions to drain on a 2-minute schedule with no
  double application.
- The generic `/v1/records` intake took calendar events, with revisions and cancellations, and needed no Mindora code
  change. In production: 9 events imported as 9 notes with provenance, and a re-import returned 9 `duplicate`.
- Retrieval: Mindora's search returned calendar notes for calendar-phrased questions. All 7 results for "calendar events
  this month" were calendar notes, and 3 of 8 for "meetings on my Google Calendar".

## Operational scope (2026-12-14)

| Source | State |
|---|---|
| Gmail | Production active |
| Google Calendar | Production active (incremental every 15 min) |
| Outlook | DEFERRED: no company mailbox yet. The provider-neutral email API and shared pipeline need no redesign to add it. |

## Gaps

1. **No end-to-end correlation id.** A Mindora note cannot be traced to the n8n execution that delivered it.
   Recommendation: add `n8nExecutionId` and `workflowId` to the record metadata and to the batch metadata.
2. **Label scheme versus the owner's labels.** Mindora writes `Mindora/<Category>/<Sub>`, while the owner searched
   `label:work`. The n8n mirror bridges this for Work and Personal; whether Mindora should write top-level labels itself
   is the owner's decision (open question).
3. **Health covers syncs, not orchestration.** Mindora's status shows account sync health. It could not show that the
   label workflow never ran. Recommendation: Mindora flags actions pending for longer than 15 minutes.
4. **Relative dates.** "What is on my schedule next week" returned no calendar note (0 of 6 results). Mindora would need
   to map relative-date questions onto event dates. This is a retrieval change and was not made.
5. **Reply decisions live in n8n, not in Mindora.** Mindora never created draft actions (its draft stage is a placeholder), and its `reply_required` rule fires on any line ending in "?", quoted text included. Workflow 08 now decides per conversation and writes drafts itself (see N8N_EMAIL_TRIAGE_AND_REPLY_DECISION_ASSESSMENT). Mindora's own column still uses the old rule. Recommendation: port `reply-decision.js` into Mindora's rules so that its UI and Gmail agree.
6. **Quota errors are classified as `failed`.** Mindora could expose `rate_limited` separately, which would make the
   403 quota case visible.

## Evidence of no unintended change

- Mindora's databases were only read, through an out-of-sandbox read-only sqlite3 process.
- The email workflow generator changed only in the guard. A copy stays in Mindora's local `artifacts/`; it is not
  committed because it holds live ids.
