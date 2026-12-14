# Start the local Phoenix server in the background. Writes data\phoenix.pid and data\server.log.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'phoenix-env.ps1')
New-Item -ItemType Directory -Force $env:PHOENIX_WORKING_DIR | Out-Null
$pidFile = Join-Path $env:PHOENIX_WORKING_DIR 'phoenix.pid'
if ((Test-Path $pidFile) -and (Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue)) { Write-Host "Phoenix already running (pid $(Get-Content $pidFile))"; return }
$exe = Join-Path $PhoenixRoot '.venv\Scripts\phoenix.exe'
$log = Join-Path $env:PHOENIX_WORKING_DIR 'server.log'
$p = Start-Process -FilePath $exe -ArgumentList 'serve' -RedirectStandardOutput $log -RedirectStandardError ($log + '.err') -WindowStyle Hidden -PassThru
$p.Id | Set-Content $pidFile
for ($i = 0; $i -lt 90; $i++) {
    try { if ((Invoke-WebRequest -UseBasicParsing -TimeoutSec 2 "http://127.0.0.1:$env:PHOENIX_PORT/healthz").StatusCode -eq 200) { Write-Host "Phoenix ready on http://127.0.0.1:$env:PHOENIX_PORT (pid $($p.Id))"; return } } catch { }
    Start-Sleep 1
}
throw "Phoenix did not answer /healthz within 90 s; see $log.err"
