# n8n for Mindora (local, 127.0.0.1 only)

- Start: `powershell -ExecutionPolicy Bypass -File C:\portfolio\Projects\Mindora\scripts\n8n\start-n8n.ps1`, then open http://127.0.0.1:5678
- Stop: `powershell -ExecutionPolicy Bypass -File C:\portfolio\Projects\Mindora\scripts\n8n\stop-n8n.ps1`
- App `D:\tools\n8n\app`; data (workflows, encrypted credentials, executions) `D:\tools\n8n\data\.n8n`; logs `D:\tools\n8n\logs`.
- Key: `D:\tools\n8n\encryption.key.dpapi` (DPAPI, this Windows user). Losing it makes stored credentials unreadable; back it up only together with the Windows profile.
- Not started at sign-in (no task yet).
