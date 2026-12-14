# Prepares this portfolio project on a new machine: checks Node.js, finds or installs n8n into .runtime\n8n-app,
# builds and renders the workflows. Never touches another n8n installation's data.
#   .\scripts\setup.ps1                     install n8n 2.50.9 locally if N8N_HOME is not set
#   $env:N8N_HOME='D:\tools\n8n\app'; .\scripts\setup.ps1   reuse an existing n8n program folder (read-only)
param([string]$N8nVersion = '2.50.9')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if (-not $node) { throw 'Node.js 22.13 or newer is required (https://nodejs.org)' }
$v = (& node -v).TrimStart('v'); $p = $v.Split('.'); if ([int]$p[0] -lt 22 -or ([int]$p[0] -eq 22 -and [int]$p[1] -lt 13)) { throw "Node.js $v is too old; 22.13+ required (node:sqlite)" }
"node $v"
if ($env:N8N_HOME -and (Test-Path (Join-Path $env:N8N_HOME 'node_modules\n8n\bin\n8n'))) { "using n8n from N8N_HOME=$env:N8N_HOME" }
else {
  $app = Join-Path $repo '.runtime\n8n-app'
  if (-not (Test-Path (Join-Path $app 'node_modules\n8n\bin\n8n'))) {
    "installing n8n@$N8nVersion into $app (several minutes, ~1 GB)"
    New-Item -ItemType Directory -Force $app | Out-Null
    & npm install --prefix $app "n8n@$N8nVersion" --no-audit --no-fund --loglevel=error
    if ($LASTEXITCODE) { throw "npm install failed ($LASTEXITCODE)" }
  }
  "n8n program folder: $app"
}
& node (Join-Path $repo 'workflows\build-workflows.js')
& node (Join-Path $repo 'scripts\render.js')
'setup done. Next: .\scripts\test.ps1'

