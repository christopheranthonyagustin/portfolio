<#
.SYNOPSIS
  Installs Mindora Personal for the current Windows user.

.DESCRIPTION
  1. Publishes a Release build to %LOCALAPPDATA%\Mindora\app (framework-dependent, needs the .NET 10 runtime).
  2. Creates %LOCALAPPDATA%\Mindora\config.json from config.example.json if it does not exist yet
     (an existing config.json is never overwritten).
  3. Registers the per-user Task Scheduler task "Mindora" that starts the worker at logon, hidden,
     without elevation, and restarts it after a failure.
  4. Starts the task and waits for the health endpoint.

  Nothing is installed system-wide, no service is created, no setting outside the current user is changed,
  and no vault file is touched. Large models and tools are not downloaded by this script
  (see docs/operations.md, "Dependencies").

.PARAMETER NoTask      Install and configure only; do not register the logon task.
.PARAMETER NoStart     Register the task but do not start it now.
.PARAMETER VaultPath   Vault to index (written to config.json only when it is created).
.PARAMETER EnablePublishing  Let Mindora write generated notes and proposals into the vault (Knowledge folder).
                       Off by default: Mindora then only reads the vault until you turn publishing on in config.json.
#>
[CmdletBinding()]
param(
    [switch]$NoTask,
    [switch]$NoStart,
    [string]$VaultPath = "C:\portfolio",
    [switch]$EnablePublishing
)
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

$root = Split-Path $PSScriptRoot -Parent
Write-Step "Checking prerequisites"
if ($DataDir.StartsWith($env:LOCALAPPDATA, [StringComparison]::OrdinalIgnoreCase) -and (Test-RedirectedAppData)) {
    throw "This PowerShell runs inside a packaged app's sandbox (for example a terminal embedded in a desktop app), where %LOCALAPPDATA% is redirected to a private folder that Task Scheduler cannot see. Run install.ps1 from a normal PowerShell window (Start menu > Windows PowerShell)."
}
$runtimes = & dotnet --list-runtimes 2>$null
if (-not ($runtimes -match "Microsoft.AspNetCore.App 10\.")) { throw "The ASP.NET Core 10 runtime is required (dotnet --list-runtimes shows none)." }
if (-not (Test-Path $VaultPath)) { throw "Vault path '$VaultPath' does not exist." }

Write-Step "Stopping a running instance (if any)"
Stop-Mindora -Quiet

# Data built from inside a desktop app's sandbox lives in that app's redirected AppData. Import a copy once,
# so the index, vectors, tokens and downloaded tools are not rebuilt or downloaded again. The original stays in place.
if (-not (Test-Path (Join-Path $DataDir "mindora.db"))) {
    $sandboxed = Get-ChildItem (Join-Path $env:LOCALAPPDATA "Packages\*\LocalCache\Local\Mindora") -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName "mindora.db") } | Select-Object -First 1
    if ($sandboxed -and -not $DataDir.StartsWith($sandboxed.FullName, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Step "Importing existing Mindora data from $($sandboxed.FullName) (copied; the original is left in place)"
        Get-Process qdrant -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "*\Mindora\tools\qdrant\*" } | Stop-Process -Force -ErrorAction SilentlyContinue
        robocopy $sandboxed.FullName $DataDir /E /XD (Join-Path $sandboxed.FullName "app") (Join-Path $sandboxed.FullName "temp") /R:1 /W:1 /NFL /NDL /NP /NJH /NJS | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Copying the existing data failed (robocopy exit $LASTEXITCODE)." }
    }
}

Write-Step "Publishing release build to $AppDir"
New-Item -ItemType Directory -Force $DataDir | Out-Null
# Build into the project's artifacts folder (never inside Mindora's data folder, whose temp area is cleaned),
# and replace the installed program only after the new build is complete.
$staging = Join-Path $root "artifacts\release\mindora"
Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
$publishLog = & dotnet publish (Join-Path $root "src\Mindora.App\Mindora.App.csproj") -c Release -o $staging --nologo -v m 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $staging "mindora.exe"))) {
    $publishLog | Select-Object -Last 30 | ForEach-Object { Write-Host $_ }
    throw "dotnet publish did not produce $staging\mindora.exe (exit $LASTEXITCODE). The installed program was left as it was."
}
if (Test-Path $AppDir) { Remove-Item $AppDir -Recurse -Force }
Copy-Item $staging $AppDir -Recurse
if (-not (Test-Path (Join-Path $AppDir "mindora.exe"))) { throw "Copying the program to $AppDir failed." }

$config = Join-Path $DataDir "config.json"
if (Test-Path $config) {
    Write-Step "Keeping existing $config"
} else {
    Write-Step "Creating $config"
    $cfg = Get-Content (Join-Path $root "config\config.example.json") -Raw | ConvertFrom-Json
    $cfg.Mindora.VaultPath = $VaultPath
    $cfg.Mindora.Publishing.Enabled = [bool]$EnablePublishing
    $qdrant = Join-Path $DataDir "tools\qdrant\qdrant.exe"
    if (Test-Path $qdrant) { $cfg.Mindora.Qdrant.ExecutablePath = $qdrant }
    $cfg | ConvertTo-Json -Depth 10 | Set-Content $config -Encoding utf8
}

if (-not $NoTask) {
    Write-Step "Registering logon task '$TaskName' for $env:USERNAME"
    # conhost --headless runs the console worker without a visible window.
    $action = New-ScheduledTaskAction -Execute "$env:WINDIR\System32\conhost.exe" -Argument "--headless `"$Exe`" run" -WorkingDirectory $AppDir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
    $trigger.Delay = "PT30S"
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 5 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $TaskName -Description "Mindora Personal knowledge worker (local only)." `
        -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    if (-not $NoStart) {
        Write-Step "Starting"
        Start-ScheduledTask -TaskName $TaskName
        if (Wait-Healthy -Seconds 60) { Write-Host "Mindora is running: $(Get-ReceiverUrl)/v1/health" -ForegroundColor Green }
        else { Write-Warning "Mindora did not answer within 60 s. Check $DataDir\logs." }
    }
}

Write-Host ""
Write-Host "Installed. Next steps:"
Write-Host "  & `"$Exe`" status          # health of SQLite, Qdrant, Ollama and media tools"
Write-Host "  & `"$Exe`" pair            # receiver URL and token for the browser extension"
