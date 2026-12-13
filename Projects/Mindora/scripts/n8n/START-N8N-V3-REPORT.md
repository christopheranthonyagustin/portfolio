# start-n8n.v3.ps1: corrected live n8n start script (2026-12-13)

**Status: BUILT and TESTED on an isolated copy. Not deployed.**
- Files: `scripts\n8n\start-n8n.v3.ps1` and `scripts\n8n\n8n-verify-key.js`
- Evidence: `v3-test-results-20261213.txt`
- n8n version: 2.50.9 (`D:\tools\n8n\app`)

## Defects fixed (v1/v2)
| Defect | v3 |
|---|---|
| The plain-text key copy (`data\.n8n\config`) was deleted unconditionally, even when n8n never became healthy | Deleted only when all three hold: n8n is healthy; `n8n-verify-key.js` confirms the key decrypts this database (data keys and every credential); the copy holds the same key. Otherwise it is kept. |
| No key check before start | Before starting: a config with a different key → exit 4, nothing changed. A key that does not decrypt the database → exit 4, not started. |
| The startup wait ended silently and the script still reported success | `-TimeoutSec` (default 180 s); early process exit is detected. On failure: redacted tail of stderr, stdout and n8n.log written to `logs\start-n8n.log`; only the started process tree is stopped; config kept; exit 5. |
| `stop-n8n.ps1` kills every process from `n8n\app\node_modules`, **including the dev n8n**, which runs from the same program files | `-Action stop` stops only the PID-file process and the owner of port 5678 when it is n8n. It refuses any process listening on 5690–5692. A stale PID reused by another program is skipped. |
| A port clash was not handled | 5678 or 5679 busy and not a healthy n8n → exit 3; dev ports 5690–5692 are refused |
| n8n inherited the caller's output pipe, so a caller capturing output hung for as long as n8n ran (found in testing) | n8n is launched through ShellExecute (no handle inheritance); cmd redirects n8n's output |
| Broker port implicit | `N8N_RUNNERS_BROKER_PORT=5679` set explicitly |

Exit codes:
- 0: ok, or already running
- 2: key file unreadable
- 3: port or dev refusal
- 4: key mismatch
- 5: not healthy
- 6: post-start key check failed
- 7: stop failed
- 9: unexpected error

Logging: `logs\start-n8n.log` with timestamps. The key is never logged; the diagnostics are redacted. The previous stdout and stderr logs are kept as `.prev`.

Task-safe: no prompts; `-NonInteractive -WindowStyle Hidden`; fixed working directory; exit codes; works detached.

## Tests (isolated root `D:\dev\n8n-v3test\root`, ports 5694/5695, test DPAPI key, one dummy test credential): 13/13 PASS
| Test | Expected → actual |
|---|---|
| T1 fresh start | 0 → 0. Healthy after 12 s. The config copy was kept, because there were no data keys yet to verify. |
| T2 start while running | 0 → 0: "already running"; no new processes |
| T3 status, T4 stop | 0, 0 → port and broker free |
| T5 restart with 1 test credential | 0 → 0. `verify: OK: data keys 2/2, credentials 1/1`; plain-text copy removed |
| T6 wrong key | 4 → 4: `data keys 0/2, credentials 0/1`; not started; database hash unchanged |
| T7 config with a different key | 4 → 4; config hash unchanged |
| T8 port in use | 3 → 3 |
| T9 timeout (4 s) | 5 → 5. Started process stopped; port free; diagnostics in the log |
| T10 dev port 5690 | 3 → 3 (refused) |
| T11 restart after the failure | 0 → 0 |
| T12 stop | 0 → 0 |
| Secret scan of all test logs | 0 hits for the test key, 0 for the test credential value |
| Live and dev listeners (5678, 5679, 5690–5692) | unchanged: none were running |

All runs captured output through a pipe, which proves the hang fix.

The dev n8n was not running, so "never touches dev" is shown by the selection rules and the T10 refusal, not by a live side-by-side run.

**Live, read-only:**
- `n8n-verify-key.js` with the live DPAPI key on the live database: `OK: data keys 2/2, credentials 0/0`.
- No plain-text config is present.
- **Live n8n is not running since the Windows restart**: nothing starts it, as no task was approved.

## Production deployment (needs approval)
Start the live n8n with v3. No data change: it creates only `D:\tools\n8n\run\n8n.pid` and `logs\start-n8n.log`.

    powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\portfolio\Projects\Mindora\scripts\n8n\start-n8n.v3.ps1

Stop: the same command with `-Action stop`. Status: `-Action status`.

The scheduled sign-in task and the switch of `import-package.ps1` from v2 to v3 are separate, later steps.

## Rollback
1. Run `start-n8n.v3.ps1 -Action stop`.
2. Start with the old `scripts\n8n\start-n8n.ps1` (unchanged).
3. Optionally delete `D:\tools\n8n\run\`.

v3 never edits the database or the key file. The only file it may delete is the plain-text config copy, and only after verification; n8n recreates it on the next start.
