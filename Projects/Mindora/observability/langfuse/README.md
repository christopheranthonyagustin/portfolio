# Langfuse for Mindora (optional, local, synthetic data only)

Status 2026-12-14: investigated and tested. See `LANGFUSE_MINDORA_ASSESSMENT.md` and `LANGFUSE_PROJECT_COMPLETION_REPORT.md`.

Langfuse is an optional second trace backend next to Arize Phoenix (`../phoenix`). **Mindora's code is not changed for
it.** Mindora already has optional OpenTelemetry export (added for Phoenix, off by default, loopback only, content off by
default, redacted, batch export). Langfuse accepts the same OTLP/HTTP protobuf spans at `/api/public/otel/v1/traces`;
the only extra is the auth header, which the OpenTelemetry .NET SDK reads from the standard
`OTEL_EXPORTER_OTLP_HEADERS` variable. Nothing about Langfuse is in Mindora's core, its config file or its install.

## Layout
| Path | What |
|---|---|
| `docker-compose.yml` | Langfuse 4.97.0 stack (web, worker, Postgres 17, ClickHouse 26.3, Redis 7, MinIO). Every port on 127.0.0.1, telemetry off, no AI gateway, no restart at boot. |
| `scripts/langfuse-env.ps1` | Creates `.env` once with random local secrets and headless-init keys; sets `LANGFUSE_HOST/PUBLIC_KEY/SECRET_KEY` for the other scripts. `.env` is git-ignored. |
| `scripts/start-langfuse.ps1`, `stop-langfuse.ps1` | `docker compose up -d` and wait for `/api/public/health`; `down` (`-RemoveData` also drops the volumes). |
| `scripts/trace-orion.js` | Runs the 9 Orion cases on a hash-verified copy of the DeepEval snapshot, modes `on`, `off`, `meta` (content off), `down` (collector unreachable). |
| `scripts/analyze.js` | `check` (completeness, hierarchy, timing, usage, cost, content, redaction), `evaluate` (experiment replay + scores), `prompt`, `model`, `compare`. |
| `runs/<stamp>-<label>/` | `run.json`, `responses.jsonl`, `langfuse-check.json`, `langfuse-experiment.json`; `raw/` is git-ignored. |

## Use
```powershell
# Docker Desktop running; images pulled once (about 4.3 GB)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-langfuse.ps1
. .\scripts\langfuse-env.ps1
node scripts\trace-orion.js D:\dev\phoenix-bin\mindora.exe 3 on traced     # any Mindora build with the Observability options
node scripts\analyze.js check runs\<stamp>-traced
node scripts\analyze.js evaluate runs\<stamp>-traced
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop-langfuse.ps1
```
UI: http://localhost:3000, login from `.env` (`LANGFUSE_INIT_USER_EMAIL` / `_PASSWORD`). Sign-up is disabled.

## Pointing Mindora at Langfuse (any run, not only these scripts)
```
MINDORA__Observability__Enabled=true
MINDORA__Observability__OtlpEndpoint=http://127.0.0.1:3000/api/public/otel/v1/traces
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic%20<base64(pk:sk)>,x-langfuse-ingestion-version=4
```
Set these only for the process being traced. Do not put them in the live config: the rules for Phoenix apply here too
(no production data, no live install, content capture only on synthetic data). Phoenix and Langfuse can both run; Mindora
exports to one endpoint at a time.

## Rules
- Synthetic Orion data only. Never the live database, vault, Qdrant collection or installed app.
- Do not change Ragas, DeepEval or Phoenix code for Langfuse work.
- Langfuse 4.x self-hosted runs in `events_only` mode: read with `/api/public/v2/observations`, `/api/public/v3/scores`,
  `/api/public/experiments`; the v1 trace, observation, score and dataset-run reads answer 404/400.
