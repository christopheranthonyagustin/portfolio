# Stops Mindora. Interrupted jobs keep their place in the durable queue and resume at the next start.
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
Stop-Mindora
if (Get-MindoraProcesses) { Write-Warning "A Mindora process is still running."; exit 1 }
Write-Host "Mindora stopped."
