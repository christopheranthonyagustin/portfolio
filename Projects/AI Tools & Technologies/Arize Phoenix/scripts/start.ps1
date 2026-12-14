# Start the local Phoenix server in the background (loopback only, telemetry off). Writes data\phoenix.pid and data\server.log.
# Needs scripts\setup.ps1 -WithServer first.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'phoenix-env.ps1')
New-Item -ItemType Directory -Force $env:PHOENIX_WORKING_DIR | Out-Null
$pidFile = Join-Path $env:PHOENIX_WORKING_DIR 'phoenix.pid'
if ((Test-Path $pidFile) -and (Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue)) { Write-Host "Phoenix already running (pid $(Get-Content $pidFile))"; return }
if (Get-NetTCPConnection -LocalPort ([int]$env:PHOENIX_PORT) -State Listen -ErrorAction SilentlyContinue) { throw "Port $env:PHOENIX_PORT is already in use by another process; stop it first (another Phoenix instance?)" }
$exe = Join-Path $PhoenixRoot '.phoenix-venv\Scripts\phoenix.exe'
if (-not (Test-Path $exe)) { throw "Phoenix is not installed; run scripts\setup.ps1 -WithServer" }
$log = Join-Path $env:PHOENIX_WORKING_DIR 'server.log'
$p = Start-Process -FilePath $exe -ArgumentList 'serve' -RedirectStandardOutput $log -RedirectStandardError ($log + '.err') -WindowStyle Hidden -PassThru
$p.Id | Set-Content $pidFile
for ($i = 0; $i -lt 120; $i++) {
    try { if ((Invoke-WebRequest -UseBasicParsing -TimeoutSec 2 "http://127.0.0.1:$env:PHOENIX_PORT/healthz").StatusCode -eq 200) { Write-Host "Phoenix ready on http://127.0.0.1:$env:PHOENIX_PORT (pid $($p.Id))"; return } } catch { }
    Start-Sleep 1
}
throw "Phoenix did not answer /healthz within 120 s; see $log.err"
