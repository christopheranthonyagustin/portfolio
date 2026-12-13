# Shared helpers for the Mindora operation scripts (dot-sourced).
$DataDir = if ($env:MINDORA__DataPath) { $env:MINDORA__DataPath } else { Join-Path $env:LOCALAPPDATA "Mindora" }
$AppDir = Join-Path $DataDir "app"
$Exe = Join-Path $AppDir "mindora.exe"
$TaskName = if ($env:MINDORA_TASK_NAME) { $env:MINDORA_TASK_NAME } else { "Mindora" }

function Write-Step([string]$m) { Write-Host "==> $m" -ForegroundColor Cyan }

function Get-ReceiverUrl {
    $port = 47821
    $cfg = Join-Path $DataDir "config.json"
    if (Test-Path $cfg) {
        $j = Get-Content $cfg -Raw | ConvertFrom-Json
        if ($j.Mindora.Receiver.Port) { $port = $j.Mindora.Receiver.Port }
    }
    "http://127.0.0.1:$port"
}

function Test-Healthy {
    try { (Invoke-RestMethod "$(Get-ReceiverUrl)/v1/health" -TimeoutSec 3).status -eq "ok" } catch { $false }
}

function Wait-Healthy([int]$Seconds = 30) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) { if (Test-Healthy) { return $true }; Start-Sleep -Milliseconds 500 }
    $false
}

function Get-MindoraProcesses {
    Get-CimInstance Win32_Process -Filter "Name = 'mindora.exe'" | Where-Object { $_.ExecutablePath -eq $Exe -and $_.CommandLine -match '\brun\b' }
}

function Stop-Mindora([switch]$Quiet) {
    # Graceful first: "mindora stop" signals the worker, which finishes or releases its current job lease.
    if (Test-Path $Exe) { & $Exe stop | Out-Null }
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($task -and $task.State -eq "Running") { Stop-ScheduledTask -TaskName $TaskName }
    foreach ($p in Get-MindoraProcesses) {
        if (-not $Quiet) { Write-Host "Mindora (pid $($p.ProcessId)) did not stop gracefully; terminating it." }
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
}


# Processes started from some packaged desktop apps (for example a terminal embedded in one) see a private,
# redirected copy of %LOCALAPPDATA%. Files written there are invisible to Task Scheduler and to every other program.
# Detected empirically: write a probe file and look for it in the per-package redirection folders.
function Test-RedirectedAppData {
    $name = "mindora-probe-$([guid]::NewGuid().ToString('N')).tmp"
    $probe = Join-Path $env:LOCALAPPDATA $name
    try {
        Set-Content -Path $probe -Value "probe"
        $redirected = @(Get-ChildItem (Join-Path $env:LOCALAPPDATA "Packages\*\LocalCache\Local\$name") -ErrorAction SilentlyContinue).Count -gt 0
        return $redirected
    }
    finally { Remove-Item $probe -Force -ErrorAction SilentlyContinue }
}