# Starts the mock stack (and, with -N8n, the portfolio n8n editor on http://127.0.0.1:5693) in the background.
param([switch]$N8n)
$repo = Split-Path -Parent $PSScriptRoot
$run = Join-Path $repo '.runtime'; New-Item -ItemType Directory -Force $run | Out-Null
$m = Start-Process node -ArgumentList "`"$repo\examples\mock-services\mock-stack.js`"" -WindowStyle Hidden -PassThru
"$($m.Id)" | Set-Content "$run\mock.pid"; "mock stack pid $($m.Id) on http://127.0.0.1:47990"
if ($N8n) {
  $js = "const l=require(process.argv[1]);const {spawn}=require('child_process');const p=require('path');" +
        "const c=spawn(process.execPath,[p.join(l.n8nHome(),'node_modules','n8n','bin','n8n'),'start'],{env:l.env(),stdio:'ignore',detached:true});c.unref();console.log(c.pid)"
  $id = & node -e $js "$repo\scripts\lib.js"
  "$id" | Set-Content "$run\n8n.pid"; "n8n pid $id on http://127.0.0.1:5693 (create the owner account on first visit)"
}
