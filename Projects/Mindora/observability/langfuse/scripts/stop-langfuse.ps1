# Stops the local Langfuse stack. Data stays in its Docker volumes unless -RemoveData is given.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stop-langfuse.ps1 [-RemoveData]
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'langfuse-env.ps1')
$args2 = @('compose', '-f', $env:LANGFUSE_COMPOSE_FILE, '--env-file', $env:LANGFUSE_ENV_FILE, 'down')
if ($RemoveData) { $args2 += '-v' }
& docker @args2
if ($LASTEXITCODE -ne 0) { throw 'docker compose down failed' }
Write-Host ("Langfuse stopped" + $(if ($RemoveData) { ' and its volumes removed' } else { ' (volumes kept)' }))
