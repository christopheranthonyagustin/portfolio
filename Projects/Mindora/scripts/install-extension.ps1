<#
.SYNOPSIS
Builds the Mindora browser extension and copies it to a stable folder that Chrome and Edge load it from.

.DESCRIPTION
The extension is not in the Chrome Web Store or Edge Add-ons: it is loaded "unpacked" from a folder. Loading it from
extension\dist breaks whenever the extension is rebuilt (the build deletes that folder), so this script copies the
build to %LOCALAPPDATA%\Mindora\extension\chromium and the browser loads it from there. After an update, run this
script again and press "Reload" on the extension in the browser.

Nothing in the vault is touched. Run it from a normal PowerShell window:
  powershell -ExecutionPolicy Bypass -File scripts\install-extension.ps1
  powershell -ExecutionPolicy Bypass -File scripts\install-extension.ps1 -OpenBrowser edge

.PARAMETER SkipBuild    Use the existing extension\dist instead of building (needs Node.js 20+ otherwise).
.PARAMETER OpenBrowser  chrome or edge: open that browser's extension page afterwards.
#>
param(
    [switch]$SkipBuild,
    [ValidateSet("", "chrome", "edge")][string]$OpenBrowser = "",
    [string]$Target = (Join-Path $env:LOCALAPPDATA "Mindora\extension")
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$ext = Join-Path $root "extension"

if (-not $SkipBuild) {
    if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw "Node.js is needed to build the extension (https://nodejs.org). Or use -SkipBuild with an existing extension\dist." }
    Push-Location $ext
    try {
        if (-not (Test-Path "node_modules")) { npm ci --no-audit --no-fund; if ($LASTEXITCODE) { throw "npm ci failed" } }
        npm run build --silent; if ($LASTEXITCODE) { throw "Extension build failed" }
        npm run package --silent; if ($LASTEXITCODE) { throw "Packaging failed" }
    }
    finally { Pop-Location }
}

$version = (Get-Content (Join-Path $ext "package.json") -Raw | ConvertFrom-Json).version
foreach ($t in "chromium", "firefox") {
    $src = Join-Path $ext "dist\$t"
    if (-not (Test-Path (Join-Path $src "manifest.json"))) { throw "extension\dist\$t is missing: run without -SkipBuild." }
    $manifest = Get-Content (Join-Path $src "manifest.json") -Raw | ConvertFrom-Json
    foreach ($f in @($manifest.background.service_worker) + @($manifest.background.scripts) + @($manifest.action.default_popup) + @($manifest.options_ui.page) + @($manifest.icons.PSObject.Properties.Value)) {
        if ($f -and -not (Test-Path (Join-Path $src $f))) { throw "dist\$t is incomplete: $f is missing. Rebuild the extension." }
    }
    $dst = Join-Path $Target $t
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item (Join-Path $src "*") $dst -Recurse -Force
}

$chromium = Join-Path $Target "chromium"
$zip = Join-Path $root "artifacts\extension\mindora-capture-chromium-$version.zip"
Write-Host ""
Write-Host "Mindora extension $version is ready to load." -ForegroundColor Green
Write-Host "  Folder to load:  $chromium"
if (Test-Path $zip) { Write-Host "  Packaged ZIP:    $zip" }
Write-Host ""
Write-Host "Chrome: open chrome://extensions, turn on Developer mode (top right), click 'Load unpacked', choose the folder above."
Write-Host "Edge:   open edge://extensions, turn on Developer mode (left), click 'Load unpacked', choose the folder above."
Write-Host "Then pin it: puzzle-piece icon in the toolbar > pin 'Mindora Capture'. The settings page opens on first install."
Write-Host "Already loaded? Press 'Reload' on the extension card instead of loading it again."
Write-Host ""
Write-Host "Pairing: run  mindora pair  (or & `"$env:LOCALAPPDATA\Mindora\app\mindora.exe`" pair) and paste the URL and token into the settings page."

if ($OpenBrowser) {
    $exe = if ($OpenBrowser -eq "edge") { "msedge" } else { "chrome" }
    $page = if ($OpenBrowser -eq "edge") { "edge://extensions" } else { "chrome://extensions" }
    try { Start-Process $exe $page } catch { Write-Warning "Could not start ${OpenBrowser}: open $page yourself." }
}
