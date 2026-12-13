# Restores a backup. Mindora is stopped first; the current database is kept as a pre-restore safety copy.
# Vectors are rebuilt from the restored registry on the next start (they are derived data).
param([Parameter(Mandatory)][string]$Backup)
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
if (-not (Test-Path $Exe)) { throw "Mindora is not installed." }
& $Exe verify-backup $Backup
if ($LASTEXITCODE -ne 0) { throw "Backup failed verification; nothing was restored." }
Stop-Mindora
& $Exe restore $Backup
if ($LASTEXITCODE -ne 0) { throw "Restore failed." }
& (Join-Path $PSScriptRoot "start.ps1")
