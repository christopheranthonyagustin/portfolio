# ADR 0013: Vault settings in the browser extension go through the loopback receiver

- Status: Accepted
- Date: 2026-12-06

## Context
The extension had no Obsidian vault settings. The vault (`C:\portfolio`) is set only in Mindora's `config.json`.

A browser extension cannot read or check an arbitrary Windows folder through browser APIs. Storing a path in `chrome.storage` would be a fake connection. The File System Access API needs a user gesture for every grant, cannot run in the background worker, and would give the browser a second, independent access path to the vault.

## Options
1. **Native Messaging host.** A small exe registered per browser, through a registry key and a host manifest that lists the allowed extension IDs.
   - Pro: no network port.
   - Con: a second program to build, sign and register for each browser (Chrome, Edge, Brave and Firefox each need their own registry entry). An unpacked extension's ID depends on its folder, so the allow list breaks when the folder moves.
   - Con: the host would be a different process from the worker that actually uses the vault, so it could not report what the running worker uses.
2. **The existing loopback receiver** (ADR 0005). Add three small endpoints next to `/v1/captures`.
   - Pro: already authenticated (pairing token, constant-time compare), loopback-only, and limited to browser-extension origins. Web pages are refused even with the token.
   - Pro: it answers from the worker that really uses the vault.
3. **File System Access API.** Rejected: see Context.

## Decision
Option 2, the existing loopback receiver.
- `GET /v1/vault` returns the folder the running worker uses, the folder saved in `config.json` and a restart-needed flag.
- `POST /v1/vault/check` checks any folder, read-only.
- `POST /v1/vault` checks a folder and, if it is usable, writes `Mindora.VaultPath` to `config.json`. It keeps a `.bak` copy, writes atomically and audits the change as `vault.configured`.
- Checks run on the worker only.
  - Refused: empty, relative, network (UNC) and drive-root paths; system folders; Mindora's data folder; missing folders; unreadable folders; folders with neither `.obsidian` nor `.md` notes.
  - Accepted with a warning: Markdown without `.obsidian`.
- Responses contain the path, yes/no checks and a note count. They never contain file names or content.
- The vault is never written by these endpoints.
- The new folder applies after a restart. The worker's services, watcher and index are built around one vault, so switching it live is not safe. The UI says a restart is needed until it happens.
- An environment-variable override (`MINDORA__VaultPath`) is reported to the user, not hidden.

## Consequences
- A stolen pairing token now also allows changing the vault path in `config.json`. It still cannot read files, and the change is audited, backed up and only takes effect after a restart. The token was already the protection for writing captures into the vault.
- Works the same in Chrome, Edge, Brave and Firefox, with no registry entries or extra program.
- An older installed worker answers 404 on these endpoints. The extension then says "update Mindora".
