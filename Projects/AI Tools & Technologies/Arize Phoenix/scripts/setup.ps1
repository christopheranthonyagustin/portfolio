# Create the project's virtual environments. Nothing is installed globally.
#   .venv          demo and tests: OpenTelemetry SDK + OTLP/HTTP exporter + pytest (requirements.txt)
#   .phoenix-venv  optional local Phoenix server (requirements-phoenix.lock.txt, arize-phoenix 23.0.0, ELv2)
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1 [-WithServer] [-Python <path>]
param(
    [switch]$WithServer,
    [string]$Python = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

function New-Venv([string]$dir) {
    if (Test-Path (Join-Path $dir 'Scripts\python.exe')) { Write-Host "Using existing $dir"; return }
    if ($Python) { & $Python -m venv $dir }
    elseif (Get-Command py -ErrorAction SilentlyContinue) { & py -3.12 -m venv $dir }
    else { & python -m venv $dir }
    if ($LASTEXITCODE -ne 0) { throw "Could not create $dir (Python 3.12 is required)" }
}

$venv = Join-Path $root '.venv'
New-Venv $venv
& (Join-Path $venv 'Scripts\python.exe') -m pip install --disable-pip-version-check -q -r (Join-Path $root 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'pip install of requirements.txt failed' }
Write-Host "Demo environment ready: $venv"

if ($WithServer) {
    $pv = Join-Path $root '.phoenix-venv'
    New-Venv $pv
    & (Join-Path $pv 'Scripts\python.exe') -m pip install --disable-pip-version-check -q -r (Join-Path $root 'requirements-phoenix.lock.txt')
    if ($LASTEXITCODE -ne 0) { throw 'pip install of requirements-phoenix.lock.txt failed' }
    Write-Host "Phoenix server environment ready: $pv"
}
