# Installation

## Requirements
- Windows 10/11 with PowerShell 5.1 (the scripts) or any OS with Python 3.12 and Docker (run the commands by hand).
- Python 3.12 (`py -3.12` or `python`). The demo venv needs 4 packages (OpenTelemetry API, SDK, OTLP/HTTP exporter, pytest).
- Docker Desktop (WSL2) for the Langfuse server. Check first:
  - CPU: 4 cores or more; RAM: about 2.5 GB free for the stack (documented VM minimum 16 GiB);
  - Disk: about 4.5 GB for images plus a few hundred MB of volumes.
- Free ports 3000 and 9090 on 127.0.0.1.
- No account, licence key, cloud service or external API.

## Steps
```powershell
cd "Projects\AI Tools & Technologies\Langfuse"
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 -PullImages   # .venv, demo\config\.env, images
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1                # offline tests, no server
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start.ps1               # Langfuse on http://localhost:3000
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 -Live          # end-to-end against the local stack
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop.ps1                # -RemoveData also drops volumes
```
`setup.ps1` writes `demo\config\.env` once with random secrets: database, ClickHouse, Redis and MinIO passwords, salt,
encryption key, NextAuth secret, and the headless-init organisation, project, API key pair and UI user. The file is
git-ignored. Delete it (and run `stop.ps1 -RemoveData`) to start over with new secrets.

## Running the demo by hand
```powershell
. .\scripts\langfuse-env.ps1                     # sets LANGFUSE_HOST, LANGFUSE_PUBLIC_KEY, LANGFUSE_SECRET_KEY
.\.venv\Scripts\python.exe demo\src\run_demo.py                                    # no tracing
.\.venv\Scripts\python.exe demo\src\run_demo.py --trace --out run.json            # metadata only
.\.venv\Scripts\python.exe demo\src\inspect_traces.py --run run.json
.\.venv\Scripts\python.exe demo\src\evaluate.py --out experiment.json             # dataset, 2 experiments, scores
.\.venv\Scripts\python.exe demo\src\run_demo.py --trace --capture-content --managed-prompt --out run2.json
.\.venv\Scripts\python.exe demo\src\inspect_traces.py --run run2.json --expect-content
```
Open http://localhost:3000 and sign in with `LANGFUSE_INIT_USER_EMAIL` / `LANGFUSE_INIT_USER_PASSWORD` from the `.env`.

## Measured on the reference machine (2026-12-14)
- Images: 4.3 GB (web 1.15 GB, worker 904 MB, ClickHouse 1.19 GB, Postgres 671 MB, MinIO 236 MB, Redis 170 MB).
- Start: about a minute from `up` to a healthy API on a warm image cache.
- Memory: 1.9 GB idle, 2.2 GB after a few hundred observations.
