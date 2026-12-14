# Security and privacy

The same controls apply to the demo and to the Mindora integration. Evidence for Mindora is in [../reports/PHOENIX_MINDORA_ASSESSMENT.md](../reports/PHOENIX_MINDORA_ASSESSMENT.md), section 10; evidence for the demo is the test suite and the recovery verification.

| Control | How | Verified |
|---|---|---|
| Off by default | no tracer provider unless `--trace` (Mindora: `Enabled=false`) | offline tests |
| Loopback only | endpoint must be http(s) on 127.0.0.1, ::1 or localhost, no credentials in the URL; otherwise the demo raises an error (Mindora logs a warning and stays off) | offline tests |
| Phoenix bound to loopback | `PHOENIX_HOST=127.0.0.1` | 2026-12-14 recovery run: listeners only on 127.0.0.1:6006 and 127.0.0.1:4317; the server's other TCP connections were all 127.0.0.1 to 127.0.0.1 |
| Phoenix telemetry and outside requests off | `PHOENIX_TELEMETRY_ENABLED=false`, `PHOENIX_ALLOW_EXTERNAL_RESOURCES=false`, cost auto-update off | resolved to False in the Mindora investigation |
| No content by default | only ids, scores, counts, decisions, timings and token counts | offline tests (including the OTLP wire bytes) and `inspect_traces.py` on a live run |
| Redaction when content is captured | bearer tokens, key=value secrets, provider keys (`sk-`, `ghp_`, `xox`), emails and opaque tokens of 40+ characters become `[REDACTED]`; text is truncated; error messages are redacted | offline tests |
| Never on the request path | batch exporter on a background thread, 2 s export timeout, bounded shutdown | offline test with an unreachable collector |
| Retention | 30 days | configuration |
| Synthetic data only | the five-document demo corpus and the invented Orion project | no production data, vault content, credentials or databases are in this folder |

## Not covered
- Phoenix authentication is off. Do not expose the server beyond loopback without `PHOENIX_ENABLE_AUTH=true`, TLS and a reviewed deployment.
- Redaction is pattern-based. It does not find names, addresses or free-text secrets that match no pattern, which is why content capture is for synthetic data only.
- The Phoenix database in `data/` is not encrypted.

## License
Phoenix is Elastic License 2.0 (source-available, not OSI open source): run it locally or internally; do not offer it to third parties as a hosted or managed service. See [LICENSE_AND_ATTRIBUTION.md](LICENSE_AND_ATTRIBUTION.md).
