<#
.SYNOPSIS
  Removes the Mindora logon task and program files for the current user.

.DESCRIPTION
  By default the knowledge database, backups, logs, secrets, Qdrant data and downloaded tools in
  %LOCALAPPDATA%\Mindora are KEPT, so a reinstall picks up where it left off.
  Pass -RemoveData to delete them as well (a final backup is written to your Documents folder first
  unless -NoFinalBackup is given). Notes in the vault, including generated Knowledge notes, are never touched.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$RemoveData,
    [switch]$NoFinalBackup
)
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

Write-Step "Stopping Mindora"
Stop-Mindora

if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Write-Step "Removing logon task '$TaskName'"
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
}

if ($RemoveData -and -not $NoFinalBackup -and (Test-Path $Exe)) {
    $target = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "Mindora-final-backup-$(Get-Date -Format yyyyMMdd-HHmmss).zip"
    Write-Step "Writing final backup to $target"
    & $Exe backup $target
    if ($LASTEXITCODE -ne 0) { throw "Final backup failed; nothing was deleted. Re-run with -NoFinalBackup to skip it." }
}

# Qdrant started by Mindora runs from the tools folder; stop it before deleting files.
Get-Process qdrant -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$DataDir*" } | Stop-Process -Force -ErrorAction SilentlyContinue

if (Test-Path $AppDir) {
    Write-Step "Removing program files $AppDir"
    Remove-Item $AppDir -Recurse -Force
}

if ($RemoveData) {
    if ($PSCmdlet.ShouldProcess($DataDir, "Delete all Mindora data")) {
        Write-Step "Removing data folder $DataDir"
        Remove-Item $DataDir -Recurse -Force
    }
} else {
    Write-Host "Data kept in $DataDir (use -RemoveData to delete it)."
}
Write-Host "Mindora uninstalled. Vault files were not changed."
