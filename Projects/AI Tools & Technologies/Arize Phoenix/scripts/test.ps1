# Run the offline tests (no Phoenix server needed). With -Live, also run the end-to-end check:
# start Phoenix, send the demo's traces, read them back over the REST API, then stop Phoenix again.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 [-Live]
param([switch]$Live)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$py = Join-Path $root '.venv\Scripts\python.exe'
if (-not (Test-Path $py)) { throw 'Run scripts\setup.ps1 first' }

Push-Location $root
try {
    & $py -m pytest
    if ($LASTEXITCODE -ne 0) { throw "offline tests failed (exit $LASTEXITCODE)" }
    if ($Live) {
        $project = 'traced-rag-demo-verify-' + (Get-Date -Format 'yyyyMMddTHHmmss')
        $startedHere = $false
        . (Join-Path $PSScriptRoot 'phoenix-env.ps1')
        $pidFile = Join-Path $env:PHOENIX_WORKING_DIR 'phoenix.pid'
        if (-not ((Test-Path $pidFile) -and (Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue))) {
            & (Join-Path $PSScriptRoot 'start.ps1'); $startedHere = $true
        }
        try {
            & $py (Join-Path $root 'demo\src\run_demo.py') --trace --project $project
            if ($LASTEXITCODE -ne 0) { throw 'run_demo.py --trace failed' }
            & $py (Join-Path $root 'demo\src\inspect_traces.py') --project $project --expect-traces 7 --expect-spans-per-trace 8
            if ($LASTEXITCODE -ne 0) { throw 'trace inspection failed' }
        }
        finally { if ($startedHere) { & (Join-Path $PSScriptRoot 'stop.ps1') } }
    }
}
finally { Pop-Location }
Write-Host 'All requested checks passed.'
