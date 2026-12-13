# Starts n8n on 127.0.0.1:5678 only (never exposed publicly). Login is n8n's own owner account (created by the owner
# in the browser on first start). Usage: powershell -ExecutionPolicy Bypass -File start-n8n.ps1
$root = 'D:\tools\n8n'
if (Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'n8n[\\/]app[\\/]node_modules[\\/]n8n' }) { "n8n is already running: http://127.0.0.1:5678"; exit 0 }
Add-Type -AssemblyName System.Security
$env:N8N_ENCRYPTION_KEY = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Join-Path $root 'encryption.key.dpapi')), $null, 'CurrentUser'))
$env:N8N_USER_FOLDER = Join-Path $root 'data'
$env:N8N_HOST = '127.0.0.1'
$env:N8N_LISTEN_ADDRESS = '127.0.0.1'
$env:N8N_PORT = '5678'
$env:N8N_PROTOCOL = 'http'
$env:WEBHOOK_URL = 'http://127.0.0.1:5678/'
$env:N8N_SECURE_COOKIE = 'false'                 # plain http on loopback only
$env:N8N_DIAGNOSTICS_ENABLED = 'false'           # no telemetry
$env:N8N_VERSION_NOTIFICATIONS_ENABLED = 'false'
$env:N8N_PERSONALIZATION_ENABLED = 'false'
$env:N8N_TEMPLATES_ENABLED = 'false'
$env:N8N_RUNNERS_ENABLED = 'true'
$env:N8N_BLOCK_ENV_ACCESS_IN_NODE = 'true'       # workflows cannot read the encryption key from the environment
$env:EXECUTIONS_DATA_PRUNE = 'true'; $env:EXECUTIONS_DATA_MAX_AGE = '336'   # keep execution logs 14 days
$env:N8N_LOG_LEVEL = 'info'; $env:N8N_LOG_OUTPUT = 'file'; $env:N8N_LOG_FILE_LOCATION = (Join-Path $root 'logs\n8n.log')
New-Item -ItemType Directory -Force (Join-Path $root 'logs') | Out-Null
Start-Process -FilePath (Join-Path $root 'app\node_modules\.bin\n8n.cmd') -ArgumentList 'start' -WorkingDirectory $root -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $root 'logs\stdout.log') -RedirectStandardError (Join-Path $root 'logs\stderr.log')
$env:N8N_ENCRYPTION_KEY = $null
# n8n copies the key into data\.n8n\config in plain text when that file is missing. It reads the file only at startup,
# so once n8n answers, remove the plain-text copy: the key then exists on disk only DPAPI-encrypted.
$cfg = Join-Path $root 'data\.n8n\config'
for ($i = 0; $i -lt 60; $i++) {
    try { if ((Invoke-WebRequest -UseBasicParsing -TimeoutSec 3 http://127.0.0.1:5678/healthz).StatusCode -eq 200) { break } } catch {}
    Start-Sleep 3
}
if (Test-Path $cfg) { Remove-Item $cfg -Force }
"n8n: http://127.0.0.1:5678 (plain-text key copy removed: $(-not (Test-Path $cfg)))"
