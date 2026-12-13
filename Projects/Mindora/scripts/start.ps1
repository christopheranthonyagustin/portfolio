# Starts Mindora through its logon task (or directly, hidden, when the task is not installed).
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
if (Test-Healthy) { Write-Host "Mindora is already running."; exit 0 }
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Start-ScheduledTask -TaskName $TaskName
} elseif (Test-Path $Exe) {
    Start-Process "$env:WINDIR\System32\conhost.exe" -ArgumentList "--headless `"$Exe`" run" -WorkingDirectory $AppDir -WindowStyle Hidden
} else {
    throw "Mindora is not installed. Run scripts\install.ps1 first."
}
if (Wait-Healthy -Seconds 60) { Write-Host "Mindora is running." -ForegroundColor Green; exit 0 }
Write-Warning "Mindora did not become healthy within 60 s. See $DataDir\logs."
exit 1
