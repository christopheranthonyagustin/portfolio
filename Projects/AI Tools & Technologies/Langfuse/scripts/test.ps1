# Run the offline tests (no Langfuse server needed). With -Live, also run the end-to-end check against the local stack:
# start Langfuse if needed, trace the demo (metadata only, then with content), read every trace back and check it,
# run the dataset experiment with scores, then stop Langfuse again if this script started it.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1 [-Live] [-SaveExamples]
param([switch]$Live, [switch]$SaveExamples)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$py = Join-Path $root '.venv\Scripts\python.exe'
if (-not (Test-Path $py)) { throw 'Run scripts\setup.ps1 first' }

Push-Location $root
try {
    & $py -m pytest
    if ($LASTEXITCODE -ne 0) { throw "offline tests failed (exit $LASTEXITCODE)" }
    if ($Live) {
        . (Join-Path $PSScriptRoot 'langfuse-env.ps1')
        $startedHere = $false
        $healthy = $false
        try { $healthy = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 3 "$env:LANGFUSE_HOST/api/public/health").StatusCode -eq 200 } catch { }
        if (-not $healthy) { & (Join-Path $PSScriptRoot 'start.ps1'); $startedHere = $true }
        $tmp = Join-Path $env:TEMP ('langfuse-demo-' + (Get-Date -Format 'yyyyMMddTHHmmss'))
        New-Item -ItemType Directory -Force $tmp | Out-Null
        $src = Join-Path $root 'demo\src'
        try {
            # 1. metadata only (the default): nothing but structure, timings, usage and scores leaves the process
            & $py (Join-Path $src 'run_demo.py') --trace --out (Join-Path $tmp 'meta.json')
            if ($LASTEXITCODE -ne 0) { throw 'run_demo.py --trace failed' }
            & $py (Join-Path $src 'inspect_traces.py') --run (Join-Path $tmp 'meta.json')
            if ($LASTEXITCODE -ne 0) { throw 'trace inspection (metadata only) failed' }
            # 2. content capture + managed prompt (synthetic data only)
            & $py (Join-Path $src 'evaluate.py') --out (Join-Path $tmp 'experiment.json')
            if ($LASTEXITCODE -ne 0) { throw 'evaluate.py failed' }
            & $py (Join-Path $src 'run_demo.py') --trace --capture-content --managed-prompt --out (Join-Path $tmp 'content.json')
            if ($LASTEXITCODE -ne 0) { throw 'run_demo.py --capture-content failed' }
            $save = @()
            if ($SaveExamples) { $save = @('--save', (Join-Path $root 'examples\synthetic_traces\demo-run.json')) }
            & $py (Join-Path $src 'inspect_traces.py') --run (Join-Path $tmp 'content.json') --expect-content @save
            if ($LASTEXITCODE -ne 0) { throw 'trace inspection (content) failed' }
            if ($SaveExamples) { Copy-Item (Join-Path $tmp 'experiment.json') (Join-Path $root 'examples\evaluation\experiment-result.json') -Force }
        }
        finally { if ($startedHere) { & (Join-Path $PSScriptRoot 'stop.ps1') } }
    }
}
finally { Pop-Location }
Write-Host 'All requested checks passed.'
