# Stops only the processes started by start.ps1 (by their recorded process ids).
$run = Join-Path (Split-Path -Parent $PSScriptRoot) '.runtime'
foreach ($f in 'mock.pid', 'n8n.pid') {
  $pf = Join-Path $run $f
  if (Test-Path $pf) { $id = [int](Get-Content $pf); if (Get-Process -Id $id -ErrorAction SilentlyContinue) { & taskkill.exe /T /F /PID $id | Out-Null; "stopped $f ($id)" }; Remove-Item $pf }
}
