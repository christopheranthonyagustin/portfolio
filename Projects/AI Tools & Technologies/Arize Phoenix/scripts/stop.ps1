# Stop the local Phoenix server started by scripts\start.ps1 (only that process and its children).
. (Join-Path $PSScriptRoot 'phoenix-env.ps1')
$pidFile = Join-Path $env:PHOENIX_WORKING_DIR 'phoenix.pid'
if (-not (Test-Path $pidFile)) { Write-Host 'No pid file; Phoenix is not running from this folder.'; return }
$id = [int](Get-Content $pidFile)
$p = Get-Process -Id $id -ErrorAction SilentlyContinue
if ($p) { & taskkill.exe /PID $id /T /F | Out-Null; Write-Host "Stopped Phoenix (pid $id and its child processes)" } else { Write-Host "Process $id is not running" }
Remove-Item $pidFile
