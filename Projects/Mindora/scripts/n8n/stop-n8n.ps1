# Stops the n8n started by start-n8n.ps1 (only processes running from D:\tools\n8n\app).
$p = Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'n8n[\\/]app[\\/]node_modules' }
if (-not $p) { "n8n is not running"; exit 0 }
$p | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue; "stopped $($_.ProcessId)" }
