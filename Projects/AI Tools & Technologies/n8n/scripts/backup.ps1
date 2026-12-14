# Backup of an n8n instance: online SQLite backup (consistent while n8n runs), the key file if given, a JSON export of
# every workflow definition, and SHA-256 sums. Restore: stop n8n, copy database.sqlite back, start n8n with the same key.
#   .\scripts\backup.ps1 [-UserFolder <folder that contains .n8n>] [-KeyFile <path>] [-Dest <folder>]
param([string]$UserFolder = (Join-Path (Split-Path -Parent $PSScriptRoot) '.runtime\n8n'), [string]$KeyFile = '', [string]$Dest = '')
$ErrorActionPreference = 'Stop'
$db = Join-Path $UserFolder '.n8n\database.sqlite'
if (-not (Test-Path $db)) { throw "no n8n database at $db" }
if (-not $Dest) { $Dest = Join-Path (Split-Path -Parent $PSScriptRoot) (".runtime\backups\n8n-" + (Get-Date -Format yyyyMMdd-HHmmss)) }
New-Item -ItemType Directory -Force $Dest | Out-Null
$js = @"
const { DatabaseSync } = require('node:sqlite');
const [src, dst, wf] = process.argv.slice(1);
const db = new DatabaseSync(src, { readOnly: true });
const rows = db.prepare('select id, name, active, nodes, connections, settings, versionId from workflow_entity').all();
require('fs').writeFileSync(wf, JSON.stringify(rows.map(r => ({ ...r, nodes: JSON.parse(r.nodes), connections: JSON.parse(r.connections), settings: r.settings ? JSON.parse(r.settings) : {} })), null, 1));
db.exec("VACUUM INTO '" + dst.replace(/'/g, "''") + "'");
const chk = new DatabaseSync(dst, { readOnly: true }).prepare('pragma integrity_check').get();
console.log('workflows', rows.length, 'integrity', Object.values(chk)[0]);
"@
& node -e $js $db (Join-Path $Dest 'database.sqlite') (Join-Path $Dest 'workflows.json')
if ($LASTEXITCODE) { throw 'backup failed' }
if ($KeyFile) { Copy-Item $KeyFile $Dest }
Get-ChildItem $Dest -File | Where-Object Name -ne 'SHA256SUMS.txt' | Get-FileHash | ForEach-Object { "$($_.Hash)  $(Split-Path $_.Path -Leaf)" } | Set-Content (Join-Path $Dest 'SHA256SUMS.txt')
"backup written to $Dest"
