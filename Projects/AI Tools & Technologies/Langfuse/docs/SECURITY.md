# Security and privacy

## Controls in this project
| Control | How | Verified by |
|---|---|---|
| Tracing off by default | `tracing.start()` returns `None` unless enabled | `test_tracing_is_off_by_default` |
| Loopback only | exporter and REST client refuse any host that is not 127.0.0.1, ::1 or localhost, or that carries credentials in the URL | `test_only_loopback_hosts_are_allowed`, `test_client_refuses_non_loopback_hosts` |
| No content by default | question, prompt, candidates and answer are exported only with `--capture-content` | `test_content_is_not_exported_by_default`; live: metadata-only run has 0 observations with I/O |
| Redaction | bearer/basic tokens, `key=value` secrets, `sk-lf-`/`pk-lf-`/`sk-`/GitHub/Slack tokens, e-mail addresses, 40+ char tokens; then truncation | `test_content_capture_exports_redacted_truncated_text`, `test_redaction_rules`; live check scans all I/O for secret patterns |
| Errors redacted | exception messages are redacted before they become span status or events | `test_error_span_attributes` |
| Export cannot block | batch processor, 2 s timeout; collector down does not slow queries | `test_a_collector_that_is_down_never_blocks_a_query` |
| Local server only | only 127.0.0.1:3000 and 127.0.0.1:9090 published; Postgres, Redis, ClickHouse and worker have no host port | `Get-NetTCPConnection` after start |
| No telemetry, no sign-up | `TELEMETRY_ENABLED=false`, `AUTH_DISABLE_SIGNUP=true` | compose file |
| Secrets | random per install in git-ignored `demo/config/.env`; nothing secret is committed | `.gitignore`, repository review |
| Synthetic data | the Orion corpus and dataset are invented | `examples/` |

## Not covered (accept or add before any real use)
- Container egress is not blocked at the network level; the stack is trusted not to call out once telemetry is off.
  For stronger assurance, run it on a host firewall rule or an internal Docker network with a reverse proxy.
- HTTP, not TLS, on loopback. Basic auth with the project key pair; keys are equivalent to full project API access.
- No backup, retention or encryption-at-rest configuration (Docker volumes on the local disk).
- Enterprise controls (audit logs, data retention, project-level RBAC, SCIM, server-side masking) are in Langfuse's
  `ee/` licence and are not used.
- The headless-init user has a random password stored in `.env`; change it in the UI if the stack lives longer.

## Using real data
Do not. If it were ever needed: keep content capture off, add masking on the client, set retention, put TLS in front,
restrict egress, and review Langfuse's licence terms for the enterprise features you need.
