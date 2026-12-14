# Prepare the project: a Python venv for the demo and tests, the local secrets file, and (with -PullImages) the
# pinned Docker images of the Langfuse stack. Nothing is installed globally; no account or API key is needed.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 [-PullImages] [-Python <path>]
param(
    [switch]$PullImages,
    [string]$Python = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

$venv = Join-Path $root '.venv'
if (-not (Test-Path (Join-Path $venv 'Scripts\python.exe'))) {
    if ($Python) { & $Python -m venv $venv }
    elseif (Get-Command py -ErrorAction SilentlyContinue) { & py -3.12 -m venv $venv }
    else { & python -m venv $venv }
    if ($LASTEXITCODE -ne 0) { throw 'Could not create .venv (Python 3.12 is required)' }
}
& (Join-Path $venv 'Scripts\python.exe') -m pip install --disable-pip-version-check -q -r (Join-Path $root 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'pip install of requirements.txt failed' }
Write-Host "Demo environment ready: $venv"

. (Join-Path $PSScriptRoot 'langfuse-env.ps1')   # creates demo\config\.env with random local secrets on first run

if ($PullImages) {
    docker info --format '{{.ServerVersion}}' *> $null
    if ($LASTEXITCODE -ne 0) { throw 'Docker is not running. Start Docker Desktop first.' }
    docker compose -f $env:LANGFUSE_COMPOSE_FILE --env-file $env:LANGFUSE_ENV_FILE pull
    if ($LASTEXITCODE -ne 0) { throw 'docker compose pull failed' }
    Write-Host 'Langfuse images pulled (about 4.3 GB on disk).'
}
