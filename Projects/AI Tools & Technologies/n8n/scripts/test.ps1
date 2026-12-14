# Runs the static checks and the reply-decision unit tests, then the end-to-end tests (real n8n CLI executions against the mock stack).
#   .\scripts\test.ps1 [-StaticOnly]
param([switch]$StaticOnly)
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
  & node (Join-Path $repo 'workflows\build-workflows.js') | Out-Null
  & node --test tests/static.test.js tests/reply-decision.test.js; $s = $LASTEXITCODE
  if ($StaticOnly) { exit $s }
  & node --test --test-concurrency=1 tests/e2e.test.js; $e = $LASTEXITCODE
  "static exit $s, e2e exit $e"
  exit ([int]($s -ne 0 -or $e -ne 0))
} finally { Pop-Location }
