# Mindora tunnel supervisor, run hidden by the logon task "Mindora Obsidian Tunnel".
# Keeps one OpenAI tunnel-client running for the ChatGPT connector and restarts it when it stops (backoff 5 s .. 5 min).
# The tunnel's control-plane key is kept encrypted for the current Windows user (DPAPI) in control-plane.key.dpapi and is
# given to tunnel-client only through its process environment. To stop for good: create stop.flag in this folder, then
# end tunnel-client. Logs: supervisor.log (this script), startup.log / startup-error.log (tunnel-client, last run).
$ErrorActionPreference = 'Continue'
$dir = Join-Path $env:APPDATA 'tunnel-client'
$exe = 'D:\tools\OpenAI-Tunnel\tunnel-client.exe'
$profileFile = Join-Path $dir 'obsidian.yaml'
$keyFile = Join-Path $dir 'control-plane.key.dpapi'
$log = Join-Path $dir 'supervisor.log'
function Write-Log([string]$m) {
    if ((Test-Path $log) -and (Get-Item $log).Length -gt 1MB) { Move-Item $log "$log.1" -Force }
    "$(Get-Date -Format o) $m" | Out-File $log -Append -Encoding utf8
}
$mutex = New-Object System.Threading.Mutex($false, 'Local\MindoraObsidianTunnelSupervisor')
if (-not $mutex.WaitOne(0)) { exit 0 }   # one supervisor only
Add-Type -AssemblyName System.Security
Remove-Item (Join-Path $dir 'stop.flag') -ErrorAction SilentlyContinue
Write-Log 'supervisor started'
$delay = 5
while ($true) {
    if (Test-Path (Join-Path $dir 'stop.flag')) { Write-Log 'stop.flag found: supervisor exits'; break }
    if (Get-Process tunnel-client -ErrorAction SilentlyContinue) { Start-Sleep 15; continue }   # one tunnel-client only
    try {
        $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyFile), $null, 'CurrentUser')
        $env:CONTROL_PLANE_API_KEY = [Text.Encoding]::UTF8.GetString($plain).Trim()
    } catch { Write-Log "cannot read the tunnel key: $($_.Exception.Message)"; Start-Sleep 60; continue }
    foreach ($f in 'startup.log', 'startup-error.log') { $p = Join-Path $dir $f; if ((Test-Path $p) -and (Get-Item $p).Length -gt 5MB) { Move-Item $p "$p.1" -Force } }
    Write-Log 'starting tunnel-client'
    $started = Get-Date
    try {
        $proc = Start-Process -FilePath $exe -ArgumentList @('run', '--profile-file', "`"$profileFile`"") -WorkingDirectory 'C:\portfolio' -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $dir 'startup.log') -RedirectStandardError (Join-Path $dir 'startup-error.log') -PassThru
    } catch { Write-Log "start failed: $($_.Exception.Message)"; $proc = $null }
    $env:CONTROL_PLANE_API_KEY = $null
    if ($proc) { $proc.WaitForExit(); Write-Log "tunnel-client exited (code $($proc.ExitCode))" }
    if (((Get-Date) - $started).TotalMinutes -gt 5) { $delay = 5 } else { $delay = [Math]::Min($delay * 2, 300) }
    Start-Sleep $delay
}
