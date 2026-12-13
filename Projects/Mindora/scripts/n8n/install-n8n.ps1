# Installs n8n persistently (owner's choice, 2026-12-12: option A, npm/npx) under D:\tools\n8n.
# App: D:\tools\n8n\app (npm prefix). Data (workflows, credentials, execution log DB): D:\tools\n8n\data\.n8n.
# The credentials encryption key is generated once and stored only encrypted for this Windows user (DPAPI) in
# D:\tools\n8n\encryption.key.dpapi; start-n8n.ps1 gives it to n8n through its process environment.
$root = 'D:\tools\n8n'
$log = Join-Path $root 'install.log'
New-Item -ItemType Directory -Force (Join-Path $root 'app'), (Join-Path $root 'data') | Out-Null
"started $(Get-Date -Format o)" | Out-File $log -Encoding utf8
& { "node $(node --version)"; "npm $(npm.cmd --version)"
    & npm.cmd install --prefix (Join-Path $root 'app') --no-audit --no-fund --loglevel=error n8n@latest
    "npm exit $LASTEXITCODE"
    & (Join-Path $root 'app\node_modules\.bin\n8n.cmd') --version } 2>&1 | Out-File $log -Append -Encoding utf8
Add-Type -AssemblyName System.Security
$keyFile = Join-Path $root 'encryption.key.dpapi'
if (-not (Test-Path $keyFile)) {
    $bytes = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $key = [Convert]::ToBase64String($bytes)
    [IO.File]::WriteAllBytes($keyFile, [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($key), $null, 'CurrentUser'))
    $key = $null
    "encryption key created (DPAPI)" | Out-File $log -Append -Encoding utf8
}
"END $(Get-Date -Format o)" | Out-File $log -Append -Encoding utf8
# Only this user, SYSTEM and Administrators may read the n8n folder (database with encrypted credentials, logs).
& icacls $root /inheritance:r /grant:r "$($env:USERNAME):(OI)(CI)F" "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" /Q 2>&1 | Out-File $log -Append -Encoding utf8
Get-ChildItem $root -Force | ForEach-Object { & icacls $_.FullName /reset /T /Q 2>&1 | Select-Object -Last 1 } | Out-File $log -Append -Encoding utf8   # children inherit from the folder
