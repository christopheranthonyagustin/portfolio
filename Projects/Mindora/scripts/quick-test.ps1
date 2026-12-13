<#
Runs only the tests relevant to what changed, so a small edit does not cost a whole-suite run.

  scripts\quick-test.ps1                      # tests for .cs files written since the last passing run
  scripts\quick-test.ps1 -Files KnowledgeReconciler.cs,RecordRenderer.cs
  scripts\quick-test.ps1 -Classes ReconciliationTests,ExternalRecordTests
  scripts\quick-test.ps1 -All                 # the whole suite (before a deploy, or when many areas changed)

A test class is selected when its file names a type declared in a changed source file, or when the test file itself
changed. Tests that call real Ollama/Qdrant (RealServicesTests, RealMediaTests, RealOllama*) are left out unless -Real.
Output is trimmed to failures and the summary line.
#>
param([string[]]$Files, [string[]]$Classes, [switch]$All, [switch]$Real, [switch]$ListOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$tests = Join-Path $root 'tests\Mindora.Tests'
$artifacts = Join-Path $env:TEMP 'mindora-quicktest-build'   # keeps test builds out of src\*\bin\Debug (the app exe)
$stamp = Join-Path $artifacts 'last-pass.stamp'

function Get-TypeNames([string]$file) {
    if (-not (Test-Path $file)) { return @() }
    [regex]::Matches((Get-Content $file -Raw), '(?m)^\s*public\s+(?:(?:sealed|static|partial|abstract|readonly)\s+)*(?:class|record|interface|enum|struct)\s+([A-Z]\w+)') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique
}

# "-Files a.cs,b.cs" arrives as one string when the script is run with powershell -File.
$Files = @($Files | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$Classes = @($Classes | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$filter = $null
if (-not $All) {
    $selected = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($c in $Classes) { [void]$selected.Add($c) }
    if ($Files.Count -eq 0 -and $Classes.Count -eq 0) {
        # Mindora is not tracked in git as files yet, so "changed" means: written since the last passing quick-test run.
        $since = if (Test-Path $stamp) { (Get-Item $stamp).LastWriteTime } else { (Get-Date).AddHours(-4) }
        $Files = Get-ChildItem (Join-Path $root 'src'), $tests -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTime -gt $since } | ForEach-Object FullName
        Write-Host "Changed since $($since.ToString('yyyy-MM-dd HH:mm')): $(@($Files | ForEach-Object { Split-Path $_ -Leaf }) -join ', ')"
    }
    $testFiles = Get-ChildItem $tests -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
    foreach ($f in $Files) {
        $path = if (Test-Path $f) { (Resolve-Path $f).Path } else { (Get-ChildItem (Join-Path $root 'src'), $tests -Recurse -Filter (Split-Path $f -Leaf) | Select-Object -First 1).FullName }
        if (-not $path) { Write-Warning "not found: $f"; continue }
        if ($path -like "$tests*") { Get-TypeNames $path | Where-Object { $_ -like '*Tests' } | ForEach-Object { [void]$selected.Add($_) }; continue }
        # A test class named after the file (ExternalRecords.cs -> ExternalRecordTests), then any test that uses its types.
        $stem = [IO.Path]::GetFileNameWithoutExtension($path).TrimEnd('s')
        foreach ($t in $testFiles) { Get-TypeNames $t.FullName | Where-Object { $_ -like "$stem*Tests" } | ForEach-Object { [void]$selected.Add($_) } }
        $types = @(Get-TypeNames $path)
        if ($types.Count -eq 0) { continue }
        $pattern = '\b(' + (($types | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')\b'
        foreach ($t in $testFiles) {
            if ((Get-Content $t.FullName -Raw) -match $pattern) { Get-TypeNames $t.FullName | Where-Object { $_ -like '*Tests' } | ForEach-Object { [void]$selected.Add($_) } }
        }
    }
    if (-not $Real) { foreach ($x in @($selected)) { if ($x -like 'Real*') { [void]$selected.Remove($x) } } }
    if ($selected.Count -eq 0) { Write-Host 'No relevant tests found (use -All for the whole suite).'; exit 0 }
    Write-Host "Test classes: $(@($selected | Sort-Object) -join ', ')"
    if ($ListOnly) { exit 0 }
    $filter = (@($selected) | ForEach-Object { "FullyQualifiedName~.$_" }) -join '|'
}
elseif (-not $Real) { $filter = 'FullyQualifiedName!~.Real' }

$dotnetArgs = @('test', $tests, '--artifacts-path', $artifacts, '-nologo', '-v', 'q', '--logger', 'console;verbosity=normal')
if ($filter) { $dotnetArgs += @('--filter', $filter) }
$ErrorActionPreference = 'Continue'   # Windows PowerShell 5.1 turns native stderr into errors; failures are read from the output
$out = & dotnet @dotnetArgs 2>&1 | ForEach-Object { "$_" }
$code = $LASTEXITCODE
# Only failures (name, message, expected/actual, first stack line), compile errors and the summary.
$out | Where-Object { $_ -notmatch '^\s*\[xUnit' } | Select-String -Pattern '^\s*(Failed |Error Message:|Assert\.|Expected:|Actual:|at Mindora\.|Passed!|Failed!|Test Run|Total tests:|Passed:|Failed:)|error CS' | ForEach-Object { $_.Line } | Select-Object -First 60
if ($code -eq 0) { New-Item -ItemType Directory -Force $artifacts | Out-Null; Set-Content $stamp (Get-Date -Format o) }
exit $code




