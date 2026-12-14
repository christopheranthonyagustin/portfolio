# Mindora observability with Arize Phoenix

This folder holds a local, isolated Arize Phoenix 23.0.0 setup and the scripts that trace Mindora's query pipeline on synthetic data. Mindora's tracing is **off by default** and exports only to a loopback endpoint.

The documents in this folder:
- Findings: [PHOENIX_MINDORA_ASSESSMENT.md](PHOENIX_MINDORA_ASSESSMENT.md)
- Closure: [PHOENIX_PROJECT_COMPLETION_REPORT.md](PHOENIX_PROJECT_COMPLETION_REPORT.md)
- Claude skill: [../../.claude/skills/phoenix-observability/SKILL.md](../../.claude/skills/phoenix-observability/SKILL.md)

| Path | What it is |
|---|---|
| `requirements.lock.txt` | pinned Python packages (arize-phoenix 23.0.0) |
| `scripts/phoenix-env.ps1` | loopback host and ports, telemetry off, no external resources, 30-day retention, storage in `data/` |
| `scripts/start-phoenix.ps1`, `scripts/stop-phoenix.ps1` | start the server in the background (pid file) and stop it again |
| `scripts/trace-orion.js` | runs the 9 Orion cases on a hash-checked temp copy of the DeepEval snapshot with tracing on (or `off` for a baseline) |
| `scripts/analyze.py` | reads the spans and writes stage timings, ClaimGate decisions, CODE annotations, a Phoenix dataset and a replay experiment |
| `scripts/compare_builds.py` | replays recorded answers of several builds as experiments on one dataset |
| `scripts/trace_tree.py` | prints one question's span tree |
| `runs/<stamp>/` | `run.json`, `responses.jsonl`, `analysis.json/.md`, `trace-examples.txt`, `console.log` (`raw/` is gitignored) |
| `data/`, `.venv/` | Phoenix database and virtual environment (gitignored) |

## Quick start (PowerShell, in this folder)

Set up the virtual environment and start Phoenix:

```powershell
py -3.12 -m venv .venv   # any CPython 3.12 (3.12.10 was used)
.venv\Scripts\python.exe -m pip install -r requirements.lock.txt
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-phoenix.ps1
```

Build Mindora into a folder outside `src`, so the Debug app is not overwritten:

```powershell
dotnet publish ..\..\src\Mindora.App -c Release -o D:\dev\phoenix-bin --artifacts-path D:\dev\phoenix-build-rel -v q
```

Trace the Orion cases (3 repeats, into the `mindora-orion` project), then analyse the run:

```powershell
node scripts\trace-orion.js D:\dev\phoenix-bin\mindora.exe 3 mindora-orion
.venv\Scripts\python.exe -I scripts\analyze.py runs\<stamp>
```

Then open http://127.0.0.1:6006 to see the traces.

Stop Phoenix when you are done:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop-phoenix.ps1
```

## Turning tracing on in Mindora

Set these keys in `config.json` under `Mindora`, or as environment variables:

| Key | Default |
|---|---|
| `Observability:Enabled` | `false` |
| `Observability:OtlpEndpoint` | `http://127.0.0.1:6006/v1/traces` (must be loopback) |
| `Observability:ProjectName` | `mindora` |
| `Observability:CaptureContent` | `false` (use `true` only for synthetic data) |
| `Observability:MaxContentChars` | `1000` |
| `Observability:ExportTimeoutMs` | `2000` |

For example, `MINDORA__Observability__Enabled=true`.

Production tracing was not enabled as part of this investigation.
