# Stop the local Langfuse stack. Data stays in its Docker volumes unless -RemoveData is given.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop.ps1 [-RemoveData]
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'langfuse-env.ps1')
$a = @('compose', '-f', $env:LANGFUSE_COMPOSE_FILE, '--env-file', $env:LANGFUSE_ENV_FILE, 'down')
if ($RemoveData) { $a += '-v' }
& docker @a
if ($LASTEXITCODE -ne 0) { throw 'docker compose down failed' }
Write-Host ('Langfuse stopped' + $(if ($RemoveData) { ' and its volumes removed' } else { ' (volumes kept)' }))
