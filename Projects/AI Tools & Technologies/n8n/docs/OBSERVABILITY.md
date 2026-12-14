# Observability

## What exists (case study, measured on 2026-12-14)

| Signal | Where | Notes |
|---|---|---|
| Execution history | `execution_entity` (status, mode, start, stop) | 1,219 executions in the first day. Success rate 99.8 %: 3 errors, all explained (a blocked spool write before the path-case fix, a planned outage test, one first-attempt import). |
| Execution duration | `stoppedAt - startedAt` | Label batch of 20: 14 to 25 s. Monitor: 5 to 20 s. 30-day import of 636 messages: 442 s. |
| Retry counts | Node `retryOnFail` attempts are not stored as a metric. The application keeps `retry_count` per message and `attempts` per action. | Use the application's counters |
| Pending jobs | `/v1/email/status` (by status, actions, dead letters), the spool `pending` minus `delivered` | Monitoring workflow 12 writes `spool/status/email-status.json` every 15 minutes |
| Failed batches | Spool files without a delivered marker | 0 undelivered at every check |
| Calendar health | `spool/status/calendar-status-<account>.json`: state OK or ATTENTION, per calendar mode, pages, events, skipped, action taken, errors | Written every run |
| Alerts | File only (no notification channel configured) | Gap: add an alert workflow (e-mail to self is out of scope: nothing may send mail) or a desktop notifier |
| Health checks | `GET /healthz` (n8n), `GET /v1/health` (application) | Used by the start script and by workflow 01 |
| Monitoring API | n8n public REST API (`/api/v1/executions`) needs an API key; `/metrics` with `N8N_METRICS=true` (Prometheus) | Not enabled. `N8N_METRICS` is available in Community. |
| OpenTelemetry | n8n 2.x has no built-in OTel trace export for workflow executions in Community; log streaming to an OTel or syslog destination is Enterprise | Documented limitation |

## Correlation n8n → application → RAG

- **Email:** provider message id → `email_messages` (identity) → `email_events` (append-only stage history) → external record and note path → indexed source. One id follows the whole path. n8n's execution id is not stored in the application.
- **Calendar:** `metadata.provenance` names the workflow, and `idempotencyKey` names the event version.
- **RAG:** the application already exports OpenTelemetry spans to Arize Phoenix and Langfuse (earlier investigations). Ingestion happens before retrieval, so the join key is the note path or source identity, not a trace id.

**Recommendation:** add the n8n execution id as a metadata field (`n8nExecution`) on deliveries. It is one expression per workflow and needs no new instrumentation. Do not add a second tracing system to n8n until there is a concrete question that the status files and the application's event log cannot answer.

## Portfolio

- Every demo writes a result or status file under `.runtime/spool`.
- `GET http://127.0.0.1:47990/__state` shows the mock's view: records, label state, actions and requests.
- The tests read these files and the mock state, not the n8n exit code, which is not reliable proof of success.
