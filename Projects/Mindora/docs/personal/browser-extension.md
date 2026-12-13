# Mindora browser extension: install, vault settings and troubleshooting

The extension ("Mindora Capture") does two things:

1. It captures the visible text of ChatGPT, Claude and Gemini conversations and sends it to Mindora on this computer.
2. It shows and changes the **Obsidian vault** Mindora uses (for example `C:\portfolio`).

It is not published in the Chrome Web Store or Edge Add-ons. You load it yourself as an *unpacked* extension.

## How the extension, Mindora and the vault connect

```
Browser extension  --HTTP on 127.0.0.1 + pairing token-->  Mindora runtime (mindora.exe run)  --file system-->  C:\portfolio
(options page, popup,                                       (loopback receiver, port 47821)                     (your Obsidian vault)
 background worker)
```

- **A browser extension cannot open folders such as `C:\portfolio`.** Browser APIs do not allow it. Saving a path in browser storage would look like a connection without being one.
- So the vault setting lives in **Mindora**, as `VaultPath` in `%LOCALAPPDATA%\Mindora\config.json`. The extension only asks the running Mindora program:
  - `GET /v1/vault`: which folder is in use, whether it is readable, whether it has a `.obsidian` folder, how many Markdown notes it has, and whether a saved change is waiting for a restart.
  - `POST /v1/vault/check`: checks another folder. This is read-only.
  - `POST /v1/vault`: checks a folder and, if it is usable, writes it to `config.json` (the previous file is kept as `config.json.bak`).
- These endpoints use the same protection as capture:
  - They answer on the loopback interface only.
  - They need the pairing token (`mindora pair`).
  - They accept requests only from browser-extension origins. Web pages are refused, even with the token.
  - They return the path, yes/no checks and a count. They never return file names or note content.
- **Mindora never writes to the vault when checking or saving this setting.** Frontmatter, tags, aliases, wikilinks, embeds and folder structure are untouched. No new vault or folder is created.
- What the extension stores (`chrome.storage.local`, kept across browser restarts and extension updates):
  - the receiver URL
  - the pairing token
  - capture on/off and per-site switches
  - the capture queue
- A new vault folder is used after Mindora restarts (`scripts\restart.ps1`). The settings page says so until then.
- If the environment variable `MINDORA__VaultPath` is set, it overrides `config.json`. The settings page warns about this.

Native Messaging was considered and not chosen; see [ADR 0013](../adr/0013-extension-vault-settings.md).

## Build

You need Node.js 20 or newer.

```powershell
cd C:\portfolio\Projects\Mindora\extension
npm ci
npm run check      # typecheck, unit tests, build, Firefox lint
npm run package    # zips to ..\artifacts\extension\
```

| Output | Path |
|---|---|
| Chrome / Edge / Brave build | `extension\dist\chromium` |
| Firefox build | `extension\dist\firefox` |
| ZIP packages | `artifacts\extension\mindora-capture-chromium-<version>.zip`, `...-firefox-<version>.zip` |
| **Folder to load in the browser** | `%LOCALAPPDATA%\Mindora\extension\chromium` (made by `scripts\install-extension.ps1`) |

Do not load `extension\dist\chromium` directly. Every build deletes and recreates that folder, so the browser would lose the extension.

## Install (one command, then load it once)

From a normal PowerShell window:

```powershell
powershell -ExecutionPolicy Bypass -File C:\portfolio\Projects\Mindora\scripts\install-extension.ps1
```

It builds the extension, checks that every file the manifest names exists, packages the ZIPs and copies the build to `%LOCALAPPDATA%\Mindora\extension\chromium`. You never edit source files to configure anything.

### Google Chrome

1. Open `chrome://extensions`.
2. Turn on **Developer mode** (top right).
3. Click **Load unpacked** and choose `%LOCALAPPDATA%\Mindora\extension\chromium`. Paste `%LOCALAPPDATA%` into the folder box; Windows expands it.
4. Click the puzzle-piece icon in the toolbar and pin **Mindora Capture**. Without pinning, the purple "M" stays hidden in that menu.
5. The settings page opens by itself the first time. If it doesn't, right-click the icon and choose **Options**.

### Microsoft Edge

1. Open `edge://extensions`.
2. Turn on **Developer mode** (left sidebar).
3. Click **Load unpacked** and choose `%LOCALAPPDATA%\Mindora\extension\chromium`.
4. Click the puzzle-piece (Extensions) icon and choose the eye icon next to **Mindora Capture** to show it in the toolbar.

Other Chromium browsers (Brave, Opera, Vivaldi) use the same folder and steps on their own extensions page. One build serves all Chromium browsers. Firefox has its own build (`dist\firefox`), because it needs a different background script and add-on id.

### Pair and choose the vault

1. Run `mindora pair` (or `& "$env:LOCALAPPDATA\Mindora\app\mindora.exe" pair`). Paste the receiver URL and token into the settings page, then click **Save** and **Test connection**.
2. The **Obsidian vault** section shows the folder Mindora uses, its status and the number of indexed sources.
3. To change it, type the folder (for example `C:\portfolio`), click **Check folder**, then **Use this folder**. Then run `scripts\restart.ps1`.

## Update

1. Run `scripts\install-extension.ps1` again.
2. On the browser's extensions page, press **Reload** on the Mindora card. Do not remove it: removing it deletes the stored token and queue.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Not on the extensions page | It was never loaded. Load it as above; it is not in any store. |
| Loaded, but no icon | It isn't pinned. Use the puzzle-piece menu (Chrome) or Extensions menu (Edge). |
| Card says "Manifest file is missing or unreadable" | The folder is wrong or was deleted by a rebuild. Run `install-extension.ps1` and load `%LOCALAPPDATA%\Mindora\extension\chromium`. |
| Extension disappeared after a rebuild | It was loaded from `extension\dist\chromium`. Load the stable folder instead. |
| Chrome shows "This extension is not from the Chrome Web Store" or turns it off at startup | Managed or enterprise policy blocks developer-mode extensions. Check `chrome://policy` (`ExtensionInstallBlocklist`, `ExtensionDeveloperModeSettings`). |
| Vault section: "Mindora is not running or not reachable" | Start Mindora: `scripts\start.ps1`, then check `mindora status`. |
| Vault section: "refused the pairing token" | Run `mindora pair` and paste the token again. |
| Vault section: "has no vault settings yet" | The installed Mindora is older than the extension. Run `scripts\install.ps1`. |
| "The folder does not exist or cannot be reached" | Typo, or a disconnected or removable drive. |
| "does not look like an Obsidian vault" | The folder has no `.obsidian` folder and no `.md` notes. Choose the vault root. |
| Notice says an environment variable overrides the setting | Remove `MINDORA__VaultPath` from your user environment variables. |

### Checking errors and logs

- **Extension errors:** on the extensions page, the Mindora card shows an **Errors** button when something failed.
- **Background worker log:** on the extensions page, click **service worker** (Chrome) or **Inspect views: service worker** (Edge) on the Mindora card. The DevTools Console shows its messages; Network shows its calls to `127.0.0.1:47821`.
- **Settings page or popup:** right-click the page or popup and choose **Inspect**.
- **Mindora side:**
  - `mindora status`
  - `mindora audit 20` shows `receiver.rejected` and `vault.configured` events
  - logs in `%LOCALAPPDATA%\Mindora\logs`

## Verification

The automated real-browser test uses a throw-away vault and data folder and never touches your real vault:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-extension-e2e.ps1 -Suite all              # Edge
powershell -ExecutionPolicy Bypass -File scripts\test-extension-e2e.ps1 -Suite vault -Browser chrome
```

See [compatibility-matrix.md](compatibility-matrix.md) for what was verified in which browser.
