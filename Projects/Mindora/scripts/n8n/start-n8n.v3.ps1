# start-n8n.v3.ps1 (2026-12-13). Starts, stops or checks the LIVE n8n on 127.0.0.1:5678. Safe for a sign-in scheduled task:
# no prompts, hidden window, fixed working directory, exit codes, log without secrets.
#   powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File start-n8n.v3.ps1 [-Action start|stop|status]
# Exit codes: 0 ok / already running; 2 key file unreadable; 3 port in use by another program or a dev port given;
#   4 key does not match the existing config or database (nothing started, nothing changed); 5 not healthy within -TimeoutSec
#   (the process it started is stopped, config kept); 6 running but post-start key check failed (config kept); 7 stop failed; 9 other error.
# The target process is identified by this instance's PID file and by owning -Port, never by process name, so the dev
# n8n (D:\dev\email-dev, ports 5690-5692) that runs from the same program files is never touched.
# Key handling: the key exists on disk DPAPI-encrypted (encryption.key.dpapi). n8n writes a plain-text copy into
# data\.n8n\config when missing; that copy is removed only after n8n is healthy AND the key has been verified to decrypt
# this database (n8n-verify-key.js) AND the copy holds the same key. Otherwise it is kept.
param(
    [ValidateSet('start', 'stop', 'status')][string]$Action = 'start',
    [string]$Root = 'D:\tools\n8n',
    [int]$Port = 5678,
    [int]$BrokerPort = 5679,
    [int]$TimeoutSec = 180,
    [string]$AppCmd = 'D:\tools\n8n\app\node_modules\.bin\n8n.cmd'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir = Join-Path $Root 'logs'
$runDir = Join-Path $Root 'run'
$pidFile = Join-Path $runDir 'n8n.pid'
$cfg = Join-Path $Root 'data\.n8n\config'
$db = Join-Path $Root 'data\.n8n\database.sqlite'
$log = Join-Path $logDir 'start-n8n.log'
New-Item -ItemType Directory -Force $logDir, $runDir | Out-Null
function Log([string]$m) { $line = "$(Get-Date -Format o) [$Action $Port] $m"; Add-Content -Path $log -Value $line; $line }
function Quit([int]$code, [string]$m) { Log "EXIT $code $m" | Out-Null; Write-Output $m; exit $code }
function Healthy { try { (Invoke-WebRequest -UseBasicParsing -TimeoutSec 3 "http://127.0.0.1:$Port/healthz").StatusCode -eq 200 } catch { $false } }
function Listener([int]$p) { $c = Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { [int]$c.OwningProcess } else { 0 } }
function CmdLine([int]$id) { (Get-CimInstance Win32_Process -Filter "ProcessId=$id" -ErrorAction SilentlyContinue).CommandLine }
function IsN8n([int]$id) { $c = CmdLine $id; $c -and $c -match '(?i)node_modules.*n8n' }
function KillTree([int]$id) { if ($id -gt 0 -and (Get-Process -Id $id -ErrorAction SilentlyContinue)) { & taskkill.exe /T /F /PID $id 2>&1 | Out-Null } }
function Redact([string]$s) { if ($script:key) { $s = $s.Replace($script:key, '[KEY]') }; $s -replace '(?i)(encryptionKey|password|token|secret|authorization)("?\s*[:=]\s*"?)[^"\s,}]+', '$1$2[REDACTED]' }
function Tail([string]$f, [int]$n) { if (Test-Path $f) { Get-Content $f -Tail $n | ForEach-Object { Log ("  " + (Split-Path $f -Leaf) + ": " + (Redact $_)) | Out-Null } } }
function ReadPid { if (Test-Path $pidFile) { $v = (Get-Content $pidFile -Raw).Trim() -split ','; @{ launcher = [int]$v[0]; server = [int]$v[1] } } else { $null } }
function RealCase([string]$p) {
    if (-not (Test-Path $p)) { New-Item -ItemType Directory -Force $p | Out-Null }
    $d = Get-Item $p; $parts = @()
    while ($d.Parent) { $parts = @($d.Parent.GetFileSystemInfos($d.Name)[0].Name) + $parts; $d = $d.Parent }
    $d.FullName.ToUpper() + ($parts -join '\')
}
function Verify([string]$k) {
    $node = (Get-Command node -ErrorAction SilentlyContinue).Source; if (-not $node) { return @{ ok = $false; text = 'node not found on PATH' } }
    $env:N8N_VERIFY_KEY = $k
    try { $t = (& $node (Join-Path $here 'n8n-verify-key.js') $db 2>&1 | Out-String).Trim(); @{ ok = ($LASTEXITCODE -eq 0); text = $t } }
    finally { $env:N8N_VERIFY_KEY = $null }
}
function StopOurs {
    $p = ReadPid; $srv = Listener $Port
    $targets = @()
    if ($p) { $targets += $p.launcher, $p.server }
    if ($srv -and (IsN8n $srv)) { $targets += $srv }
    $targets = $targets | Where-Object { $_ -gt 0 -and (IsN8n $_) } | Select-Object -Unique   # a stale PID reused by another program is skipped
    foreach ($t in $targets) {
        $owns = @(Get-NetTCPConnection -State Listen -OwningProcess $t -ErrorAction SilentlyContinue | ForEach-Object { $_.LocalPort })
        if ($owns | Where-Object { $_ -ge 5690 -and $_ -le 5692 }) { Log "  refused to stop pid ${t}: it listens on a dev port ($($owns -join ','))" | Out-Null; continue }
        if (Get-Process -Id $t -ErrorAction SilentlyContinue) { KillTree $t; Log "  stopped pid $t (tree)" | Out-Null }
    }
    for ($i = 0; $i -lt 20 -and ((Listener $Port) -or (Listener $BrokerPort)); $i++) { Start-Sleep 1 }
    if (Test-Path $pidFile) { Remove-Item $pidFile -Force }
    -not (Listener $Port)
}

try {
    if ($Port -in 5690..5692 -or $BrokerPort -in 5690..5692) { Quit 3 "ports $Port/$BrokerPort include a dev n8n port (5690-5692): refused" }
    if ($Root -like 'D:\dev\email-dev*') { Quit 3 "root $Root is the dev n8n: refused" }

    if ($Action -eq 'status') {
        $p = ReadPid; Quit 0 "healthy=$(Healthy) listener=$(Listener $Port) pidfile=$(if ($p) { "$($p.launcher),$($p.server)" } else { 'none' }) config_present=$(Test-Path $cfg)"
    }
    if ($Action -eq 'stop') {
        if (StopOurs) { Quit 0 "n8n on $Port stopped" } else { Quit 7 "port $Port still in use after stop (pid $(Listener $Port))" }
    }

    # ---- start ----
    Log "start requested (root $Root, broker $BrokerPort, timeout $TimeoutSec s, user $env:USERNAME, interactive $([Environment]::UserInteractive))" | Out-Null
    $srv = Listener $Port
    if ($srv) {
        if ((IsN8n $srv) -and (Healthy)) { if (-not (Test-Path $pidFile)) { "0,$srv" | Set-Content $pidFile }; Quit 0 "n8n already running on 127.0.0.1:$Port (pid $srv)" }
        Quit 3 "port $Port is in use by pid $srv ($((Get-Process -Id $srv -ErrorAction SilentlyContinue).ProcessName)), not a healthy n8n: not started"
    }
    $b = Listener $BrokerPort
    if ($b) { Quit 3 "task-runner broker port $BrokerPort is in use by pid $b ($((Get-Process -Id $b -ErrorAction SilentlyContinue).ProcessName)): not started" }
    if (-not (Test-Path $AppCmd)) { Quit 9 "n8n program not found: $AppCmd" }

    try {
        Add-Type -AssemblyName System.Security
        $script:key = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Join-Path $Root 'encryption.key.dpapi')), $null, 'CurrentUser'))
    } catch { Quit 2 "cannot read the DPAPI key file $(Join-Path $Root 'encryption.key.dpapi'): $($_.Exception.GetType().Name)" }
    if (-not $script:key) { Quit 2 'key file is empty' }

    # The persisted config, if present, must hold the same key; it is never changed here.
    if (Test-Path $cfg) {
        $ck = $null; try { $ck = (Get-Content $cfg -Raw | ConvertFrom-Json).encryptionKey } catch {}
        if ($ck -and $ck -ne $script:key) { Quit 4 "data\.n8n\config holds a different encryption key than encryption.key.dpapi: not started, config unchanged" }
        Log "config present; key matches: $([bool]$ck)" | Out-Null
    }
    $pre = Verify $script:key; Log "pre-start $($pre.text)" | Out-Null
    if (-not $pre.ok) { Quit 4 "the key does not decrypt this n8n database ($($pre.text)): not started, nothing changed" }

    foreach ($f in 'stdout.log', 'stderr.log') { $fp = Join-Path $logDir $f; if (Test-Path $fp) { Move-Item $fp "$fp.prev" -Force } }
    $env:N8N_ENCRYPTION_KEY = $script:key
    $env:N8N_USER_FOLDER = Join-Path $Root 'data'
    $env:N8N_HOST = '127.0.0.1'; $env:N8N_LISTEN_ADDRESS = '127.0.0.1'; $env:N8N_PORT = "$Port"; $env:N8N_PROTOCOL = 'http'
    $env:N8N_RUNNERS_ENABLED = 'true'; $env:N8N_RUNNERS_BROKER_PORT = "$BrokerPort"
    $env:WEBHOOK_URL = "http://127.0.0.1:$Port/"
    $env:N8N_SECURE_COOKIE = 'false'                 # plain http on loopback only
    $env:N8N_DIAGNOSTICS_ENABLED = 'false'; $env:N8N_VERSION_NOTIFICATIONS_ENABLED = 'false'
    $env:N8N_PERSONALIZATION_ENABLED = 'false'; $env:N8N_TEMPLATES_ENABLED = 'false'
    # Mindora email spool only. n8n compares this with the file's real path case-sensitively, so pass the on-disk spelling
    # (the folder is D:\Tools, not D:\tools: a different case blocks every spool write with 'Access to the file is not allowed').
    $env:N8N_RESTRICT_FILE_ACCESS_TO = RealCase (Join-Path $Root 'spool')
    $env:N8N_BLOCK_ENV_ACCESS_IN_NODE = 'true'       # workflows cannot read the key from the environment
    $env:EXECUTIONS_DATA_PRUNE = 'true'; $env:EXECUTIONS_DATA_MAX_AGE = '336'
    $env:N8N_LOG_LEVEL = 'info'; $env:N8N_LOG_OUTPUT = 'file'; $env:N8N_LOG_FILE_LOCATION = Join-Path $logDir 'n8n.log'
    # Launched through ShellExecute (no -Redirect*), so n8n does not inherit this script's own stdout/stderr handles: a caller
    # that captures this script's output (task, supervisor, pipe) is not kept waiting by the long-running n8n. cmd redirects n8n's output.
    $so = Join-Path $logDir 'stdout.log'; $se = Join-Path $logDir 'stderr.log'
    $proc = Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -ArgumentList "/d /c `"`"$AppCmd`" start 1>>`"$so`" 2>>`"$se`"`"" -WorkingDirectory $Root -WindowStyle Hidden -PassThru
    $env:N8N_ENCRYPTION_KEY = $null
    $null = $proc.Handle
    "$($proc.Id),0" | Set-Content $pidFile
    Log "launched pid $($proc.Id); waiting up to $TimeoutSec s for /healthz" | Out-Null

    $t0 = Get-Date; $ok = $false
    while (((Get-Date) - $t0).TotalSeconds -lt $TimeoutSec) {
        if (Healthy) { $ok = $true; break }
        if ($proc.HasExited) { break }
        Start-Sleep 2
    }
    $secs = [int]((Get-Date) - $t0).TotalSeconds
    if (-not $ok) {
        $why = if ($proc.HasExited) { "process exited early (code $($proc.ExitCode))" } else { "no healthy answer within $TimeoutSec s" }
        Log "FAILED: $why; diagnostics (redacted):" | Out-Null
        Tail (Join-Path $logDir 'stderr.log') 25; Tail (Join-Path $logDir 'stdout.log') 15; Tail (Join-Path $logDir 'n8n.log') 15
        KillTree $proc.Id; $s = Listener $Port; if ($s -and (IsN8n $s)) { KillTree $s }
        if (Test-Path $pidFile) { Remove-Item $pidFile -Force }
        Quit 5 "n8n did not become healthy: $why. The process it started was stopped; config and data were kept. See $log"
    }
    $srv = Listener $Port
    "$($proc.Id),$srv" | Set-Content $pidFile
    Log "healthy after $secs s (server pid $srv)" | Out-Null

    $post = Verify $script:key; Log "post-start $($post.text)" | Out-Null
    $removed = $false
    if ($post.ok -and $post.text -like 'verify: OK*' -and (Test-Path $cfg)) {
        $ck = $null; try { $ck = (Get-Content $cfg -Raw | ConvertFrom-Json).encryptionKey } catch {}
        if ($ck -eq $script:key) { Remove-Item $cfg -Force; $removed = $true }
    }
    $script:key = $null
    if (-not $post.ok) { Quit 6 "n8n is running on 127.0.0.1:$Port but the key check after start failed ($($post.text)); config kept" }
    Quit 0 "n8n running on 127.0.0.1:$Port (healthy after $secs s; plain-text key copy removed: $removed; still present: $(Test-Path $cfg))"
}
catch {
    $env:N8N_ENCRYPTION_KEY = $null; $env:N8N_VERIFY_KEY = $null
    Quit 9 ("unexpected error: " + (Redact $_.Exception.Message))
}
