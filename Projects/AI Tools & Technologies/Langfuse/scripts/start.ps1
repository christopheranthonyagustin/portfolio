# Start the local Langfuse stack (Docker Desktop must be running) and wait until the API is healthy.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start.ps1 [-TimeoutSec 300]
param([int]$TimeoutSec = 300)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'langfuse-env.ps1')

docker info --format '{{.ServerVersion}}' *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running. Start Docker Desktop first.' }
$busy = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -in 3000, 9090 }
$ours = docker ps --filter "label=com.docker.compose.project=$env:LANGFUSE_COMPOSE_PROJECT" -q
if ($busy -and -not $ours) { throw 'Port 3000 or 9090 is already in use (another Langfuse stack, e.g. Mindora''s, may be running). Stop it first.' }

docker compose -f $env:LANGFUSE_COMPOSE_FILE --env-file $env:LANGFUSE_ENV_FILE up -d --quiet-pull
if ($LASTEXITCODE -ne 0) { throw 'docker compose up failed' }

$deadline = (Get-Date).AddSeconds($TimeoutSec)
$ok = $false
while ((Get-Date) -lt $deadline) {
    try {
        $r = Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 "$env:LANGFUSE_HOST/api/public/health"
        if ($r.StatusCode -eq 200) { $ok = $true; break }
    } catch { }
    Start-Sleep -Seconds 3
}
if (-not $ok) { throw "Langfuse did not become healthy within $TimeoutSec s (docker compose -p $env:LANGFUSE_COMPOSE_PROJECT logs langfuse-web)" }
Write-Host "Langfuse ready at $env:LANGFUSE_HOST (project $env:LANGFUSE_PROJECT_ID; UI login in demo\config\.env)"
