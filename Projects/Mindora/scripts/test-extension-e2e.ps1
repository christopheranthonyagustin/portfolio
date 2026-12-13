# Real-browser end-to-end tests of the extension against a temporary Mindora receiver.
# Uses a throw-away data folder and vaults under %LOCALAPPDATA%\Mindora\temp\e2e and port 47899,
# so the real Mindora instance and the real vault are not touched.
#   -Suite capture : capture from ChatGPT/Claude/Gemini fixtures (default, as before)
#   -Suite vault   : Obsidian vault settings, popup, browser restart, runtime restart
#   -Suite all     : both
#   -Browser       : msedge (default), chrome, or a browser .exe path
param([string]$Browser = "", [switch]$Live, [ValidateSet("capture", "vault", "all")][string]$Suite = "capture")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$e2e = Join-Path $env:LOCALAPPDATA "Mindora\temp\e2e"
Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$e2e\data", "$e2e\vault\.obsidian", "$e2e\vault-alt\.obsidian", "$e2e\vault\Projects" | Out-Null
# Small Obsidian vaults with frontmatter, tags, aliases, wikilinks and embeds (hashed before and after the vault test).
Set-Content -Encoding utf8 "$e2e\vault\Home.md" "---`ntags: [home]`naliases: [Start]`n---`n# Home`n`nSee [[Projects/Alpha]] and ![[diagram.png]]."
Set-Content -Encoding utf8 "$e2e\vault\Projects\Alpha.md" "# Alpha`n`nBack to [[Home]]. #project"
Set-Content -Encoding utf8 "$e2e\vault-alt\Other.md" "# Other vault`n`n[[Home]]"

Push-Location $root
try {
    dotnet build src\Mindora.App -c Debug -v q | Out-Null
    $exe = Get-ChildItem src\Mindora.App\bin\Debug -Recurse -Filter mindora.exe | Select-Object -First 1 -ExpandProperty FullName
    Push-Location extension; npm run build --silent | Out-Null; Pop-Location

    # The vault comes from config.json (not an environment variable) so a change saved from the extension applies after a restart.
    $cfgJson = @{ Mindora = @{ VaultPath = "$e2e\vault" } } | ConvertTo-Json -Depth 4
    [IO.File]::WriteAllText("$e2e\data\config.json", $cfgJson, (New-Object Text.UTF8Encoding $false))
    $env:MINDORA__DataPath = "$e2e\data"
    $env:MINDORA__Receiver__Port = "47899"; $env:MINDORA__Qdrant__Collection = "mindora_e2e"
    $token = ((& $exe pair) | Select-String "Token:").ToString().Split(":")[1].Trim()
    $proc = Start-Process $exe -ArgumentList "run" -WindowStyle Hidden -PassThru -RedirectStandardOutput "$e2e\run.out" -RedirectStandardError "$e2e\run.err"
    $code = 0
    try {
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $deadline) {
            try { Invoke-RestMethod http://127.0.0.1:47899/v1/health | Out-Null; break } catch { Start-Sleep -Milliseconds 500 }
        }
        Push-Location extension
        try {
            if ($Suite -in "capture", "all") {
                $script = if ($Live) { "tests/e2e/live-chatgpt-e2e.mjs" } else { "tests/e2e/browser-e2e.mjs" }
                $nodeArgs = @($script, "http://127.0.0.1:47899", $token, "$e2e\data\mindora.db")
                if ($Browser) { $nodeArgs += $Browser }
                node @nodeArgs; if ($LASTEXITCODE) { $code = $LASTEXITCODE }
            }
            if ($Suite -in "vault", "all") {
                $nodeArgs = @("tests/e2e/vault-e2e.mjs", "http://127.0.0.1:47899", $token, "$e2e\vault", "$e2e\vault-alt", $exe)
                if ($Browser) { $nodeArgs += $Browser }
                node @nodeArgs; if ($LASTEXITCODE) { $code = $LASTEXITCODE }
            }
        }
        finally { Pop-Location }
    }
    finally {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Get-Process mindora -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force -ErrorAction SilentlyContinue
        Remove-Item Env:MINDORA__DataPath, Env:MINDORA__Receiver__Port, Env:MINDORA__Qdrant__Collection -ErrorAction SilentlyContinue
    }
    exit $code
}
finally { Pop-Location }
