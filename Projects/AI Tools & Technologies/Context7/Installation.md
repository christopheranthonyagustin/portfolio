# Installation

## Environment found before the change
| Item | Value |
|---|---|
| Node.js / npm | 24.18.0 / 11.16.0. No upgrade needed (the `ctx7` tool needs 22.13, the local MCP package 20.18.1) |
| Claude Code | 2.1.346, no MCP servers of its own configured; two claude.ai connectors (Docs, Gmail) |
| Codex CLI | 0.179.0, existing servers `codex_app`, `cua_repl`, `node_repl` |
| Existing Context7 entries | None active (only an uninstalled plugin listing in the Claude marketplace cache) |

## Method chosen
The remote MCP server `https://mcp.context7.com/mcp`, from the [official client list](https://context7.com/docs/resources/all-clients). It needs no package on this computer and works without an API key. The `ctx7 setup` command was not used because it signs in and creates an API key.

## Steps
1. Backed up `.claude.json`, `.claude\settings.json` and `.codex\config.toml`, with SHA-256 sums, to `D:\dev\context7-setup\backup-20261220-140620`.
2. Added the server to both tools:

```powershell
claude mcp add --scope user --transport http context7 https://mcp.context7.com/mcp
```
```powershell
codex mcp add context7 --url https://mcp.context7.com/mcp
```
3. Added an instruction file with privacy rules for each tool ([Configuration](Configuration.md)).

**Codex signed in by OAuth.** `codex mcp add` detected OAuth support and opened the browser, and the sign-in completed during the command. The requested scopes were `profile`, `email` and `offline_access`. This was not planned. The server also answers without sign-in, so it can be removed with the logout command below.

## Undo
```powershell
codex mcp logout context7
```
```powershell
codex mcp remove context7
```
```powershell
claude mcp remove context7 --scope user
```
Then delete `%USERPROFILE%\.claude\rules\context7.md` and `%USERPROFILE%\.codex\AGENTS.md`. Both were new files.
