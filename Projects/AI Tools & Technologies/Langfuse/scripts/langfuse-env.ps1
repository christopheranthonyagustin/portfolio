# Creates (once) and loads the local Langfuse settings in demo\config\.env (git-ignored; secrets never leave this folder).
# Dot-source it:  . scripts\langfuse-env.ps1
# Every secret is random and local to this disposable stack. The headless init creates one organization, one project
# with these API keys, and one local user (sign-up is disabled). No cloud account, licence key or paid API is used.
$ErrorActionPreference = 'Stop'
$LangfuseRoot = Join-Path (Split-Path $PSScriptRoot -Parent) 'demo\config'
$envFile = Join-Path $LangfuseRoot '.env'

function New-Hex([int]$bytes) {
    $b = New-Object byte[] $bytes
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    ($b | ForEach-Object { $_.ToString('x2') }) -join ''
}

if (-not (Test-Path $envFile)) {
    $project = 'langfuse-portfolio'
    $lines = @(
        "COMPOSE_PROJECT_NAME=$project",
        'LANGFUSE_PORT=3000',
        'LANGFUSE_MINIO_PORT=9090',
        "POSTGRES_PASSWORD=$(New-Hex 16)",
        "CLICKHOUSE_PASSWORD=$(New-Hex 16)",
        "REDIS_AUTH=$(New-Hex 16)",
        "MINIO_ROOT_PASSWORD=$(New-Hex 16)",
        "SALT=$(New-Hex 16)",
        "ENCRYPTION_KEY=$(New-Hex 32)",
        "NEXTAUTH_SECRET=$(New-Hex 32)",
        'LANGFUSE_INIT_ORG_ID=local-org',
        'LANGFUSE_INIT_ORG_NAME=Local',
        "LANGFUSE_INIT_PROJECT_ID=$project",
        "LANGFUSE_INIT_PROJECT_NAME=$project",
        "LANGFUSE_INIT_PROJECT_PUBLIC_KEY=pk-lf-$(New-Hex 16)",
        "LANGFUSE_INIT_PROJECT_SECRET_KEY=sk-lf-$(New-Hex 16)",
        'LANGFUSE_INIT_USER_EMAIL=admin@langfuse.local',
        'LANGFUSE_INIT_USER_NAME=Local admin',
        "LANGFUSE_INIT_USER_PASSWORD=$(New-Hex 12)"
    )
    [System.IO.File]::WriteAllLines($envFile, $lines, (New-Object System.Text.UTF8Encoding $false))
    Write-Host "Created $envFile (random local secrets)"
}

$cfg = @{}
foreach ($l in Get-Content $envFile) { if ($l -match '^\s*([A-Z0-9_]+)=(.*)$') { $cfg[$Matches[1]] = $Matches[2] } }
$env:LANGFUSE_COMPOSE_FILE = Join-Path $LangfuseRoot 'docker-compose.yml'
$env:LANGFUSE_ENV_FILE = $envFile
$env:LANGFUSE_COMPOSE_PROJECT = $cfg['COMPOSE_PROJECT_NAME']
$env:LANGFUSE_HOST = "http://127.0.0.1:$($cfg['LANGFUSE_PORT'])"
$env:LANGFUSE_PROJECT_ID = $cfg['LANGFUSE_INIT_PROJECT_ID']
$env:LANGFUSE_PUBLIC_KEY = $cfg['LANGFUSE_INIT_PROJECT_PUBLIC_KEY']
$env:LANGFUSE_SECRET_KEY = $cfg['LANGFUSE_INIT_PROJECT_SECRET_KEY']
