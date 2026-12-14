# Installation

Verified on 2026-12-14 on Windows 11 with CPython 3.12.10, from a clean copy of this folder outside the portfolio repository (see [../reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md](../reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md)). Nothing is installed globally, and Mindora is not needed.

## Requirements
- Windows PowerShell 5.1 or later.
- Python 3.12 (`py -3.12`, or pass `-Python <path>` to `setup.ps1`).
- Disk: `.venv` measured 35 MB. The optional Phoenix server environment `.phoenix-venv` measured 661 MB (149 packages, including pandas, SQLAlchemy and the Phoenix UI).
- Network access to PyPI during setup only. Phoenix itself makes no outside requests with the settings in `scripts/phoenix-env.ps1`.

## Steps (from the project root)

1. Demo and tests:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1
   ```
   Expected: `25 passed`.

2. Optional local Phoenix server (arize-phoenix 23.0.0, from `requirements-phoenix.lock.txt`):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 -WithServer
   ```
   This took about 4 minutes on the test machine with a warm pip cache.

3. End-to-end check (starts Phoenix if it is not running, sends the demo's traces to a new project, reads them back, stops Phoenix if it started it):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 -Live
   ```
   Expected: `7 traces, 56 spans`, `ClaimGate rejections: 2`, `All trace checks passed.`

4. Manual use:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start.ps1
   .venv\Scripts\python.exe demo\src\run_demo.py --trace
   start http://127.0.0.1:6006
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop.ps1
   ```

## What gets created
| Path | What | In git |
|---|---|---|
| `.venv/` | demo environment | no |
| `.phoenix-venv/` | Phoenix server environment | no |
| `data/` | Phoenix SQLite store, `phoenix.pid`, `server.log` | no |

To remove everything, stop Phoenix and delete those three folders.

## Troubleshooting
| Symptom | Cause and fix |
|---|---|
| `Could not create .venv (Python 3.12 is required)` | No `py -3.12`. Install Python 3.12 or pass `-Python C:\path\to\python.exe`. |
| `Port 6006 is already in use by another process` | Another Phoenix (for example Mindora's `observability/phoenix`) is running. Stop it with its own stop script, then retry. |
| `Phoenix did not answer /healthz within 120 s` | Read `data\server.log.err`. First start creates the database, which is slower. |
| `run_demo.py --trace` raises `tracing endpoint must be http(s) on 127.0.0.1, ::1 or localhost` | The loopback rule refused the endpoint. Use a local Phoenix. |
| The demo prints answers but Phoenix shows no project | Phoenix was not running when the demo ran; spans are dropped after the 2 s export timeout. Start Phoenix and run again. |
| `inspect_traces.py` reports `carries content although capture was off` | Spans of a `--capture-content` run were checked without `--expect-content`, or two runs share a project. Use a new `--project` name per run. |
| `stop.ps1` says `No pid file` | Phoenix was not started from this folder; nothing of this project is running. |
