# Turns vault publishing on (or off) and sets where generated notes go, then restarts Mindora.
# Run from a normal PowerShell window (not a terminal embedded in another app), like install.ps1.
#   powershell -ExecutionPolicy Bypass -File scripts\set-publishing.ps1 -KnowledgeFolder "Projects/Mindora/Knowledge"
#   powershell -ExecutionPolicy Bypass -File scripts\set-publishing.ps1 -Off
param(
    [string]$KnowledgeFolder = "Knowledge",
    [switch]$Off,
    [string]$ConfigPath = (Join-Path $env:LOCALAPPDATA "Mindora\config.json"),
    [switch]$NoRestart
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $ConfigPath)) { throw "Config not found: $ConfigPath. Run scripts\install.ps1 first." }

$folder = $KnowledgeFolder.Replace("\", "/").Trim("/")
if ($folder -eq "" -or $folder -match '(^|/)\.\.(/|$)' -or $folder -match '^[A-Za-z]:' ) {
    throw "KnowledgeFolder must be a path inside the vault, relative to it (for example Projects/Mindora/Knowledge)."
}
$proposals = "$folder/_Mindora Proposals"

$backup = "$ConfigPath.bak"
Copy-Item $ConfigPath $backup -Force
$cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json
$m = $cfg.Mindora
$oldProposals = $m.Publishing.ProposalsFolder
$m.Publishing.Enabled = -not $Off
$m.Publishing.KnowledgeFolder = $folder
$m.Publishing.ProposalsFolder = $proposals
# Proposals are drafts for your review, so they are not read back in as knowledge.
$excluded = @($m.Vault.ExcludedRelativePaths | Where-Object { $_ -and $_ -ne $oldProposals -and $_ -ne $proposals })
$m.Vault.ExcludedRelativePaths = @($excluded + $proposals)
$json = $cfg | ConvertTo-Json -Depth 20
[IO.File]::WriteAllText($ConfigPath, $json, (New-Object Text.UTF8Encoding $false))

$vault = $m.VaultPath
Write-Host "Publishing: $(if ($Off) { 'off' } else { 'on' })"
Write-Host "Generated notes: $(Join-Path $vault $folder)"
Write-Host "Proposals:       $(Join-Path $vault $proposals)"
Write-Host "Previous config saved as $backup"

if (-not $NoRestart) { & (Join-Path $PSScriptRoot "restart.ps1") }
