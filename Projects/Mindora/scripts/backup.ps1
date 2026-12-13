# Creates a verified backup (SQLite online backup + manifest with SHA-256 hashes). Safe while Mindora runs.
param([string]$Target = "")
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
if (-not (Test-Path $Exe)) { throw "Mindora is not installed." }
$out = if ($Target) { & $Exe backup $Target } else { & $Exe backup }
if ($LASTEXITCODE -ne 0) { throw "Backup failed." }
$out
$zip = ($out | Select-String "backup created: (.+)$").Matches[0].Groups[1].Value.Trim()
& $Exe verify-backup $zip
exit $LASTEXITCODE
