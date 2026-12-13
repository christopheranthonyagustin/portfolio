# Compatibility matrix

Status words:
- **Validated** means it ran here with real software and passed.
- **Lint/unit only** means it was checked by static validation and unit tests, but not run in that product.
- **Expected** means it shares code with a validated target, but was not checked.

## Browsers (capture extension, MV3)

| Browser | Package | Status | Notes |
|---|---|---|---|
| Microsoft Edge 157 | chromium | **Validated** | Real-browser e2e: extension loaded, paired through the options page, captures delivered to a real receiver for all three providers (synthetic pages served at real provider URLs). Vault settings e2e on 2026-12-06 (12 checks): vault shown, unavailable and relative paths refused, another vault saved and applied after a runtime restart, settings kept across a browser restart, popup connected, vault files unchanged. |
| Google Chrome 157 | chromium | **Validated** (vault settings, popup) | The vault settings e2e passed the same 12 checks on 2026-12-06. Chrome ignores `--load-extension`, so the test loads the unpacked build with the DevTools command `Extensions.loadUnpacked`, the same unpacked load as the button. The capture e2e was not run in Chrome; it uses the same build and code as Edge. To install by hand: chrome://extensions → Developer mode → Load unpacked → `%LOCALAPPDATA%\Mindora\extension\chromium` (see [browser-extension.md](browser-extension.md)). |
| Brave | chromium | Expected | Not installed on this machine |
| Firefox 140+ (desktop) | firefox | Lint/unit only | `web-ext lint`: 0 errors and 0 warnings. Load it via about:debugging → This Firefox → Load Temporary Add-on → `extension/dist/firefox/manifest.json` (signing is needed for a permanent install). In Firefox you must grant the site permissions when asked. |
| Firefox for Android | firefox | Not targeted | The manifest allows 142+, but this was not tested |

## AI providers (visible DOM adapters)

| Provider | URL pattern | Status |
|---|---|---|
| ChatGPT | chatgpt.com/c/…, chatgpt.com/uc/… (signed out), chat.openai.com/c/… | Validated on synthetic fixtures (including the markup ChatGPT used on 2026-12-06) and **live on chatgpt.com, signed out, in Edge 157 on 2026-12-06**: user and assistant turns stored, python code block kept. The Firefox build shares the same adapter code. The signed-in layout (a different app shell) is covered by a fixture built from a structure-only outline of your real page on 2026-12-06; confirmed working live in Firefox, signed in, on 2026-12-06 (12 messages found and delivered, as reported by the options page). |
| Claude | claude.ai/chat/… | Validated on synthetic fixtures in jsdom and Edge. Confirmed live in Firefox, signed in, on 2026-12-06 (2 messages found and delivered, as reported by the options page; the stored text was not inspected). The streaming turn is correctly held back. |
| Gemini | gemini.google.com/app/… | Validated on synthetic fixtures in jsdom and Edge. Confirmed live in Firefox, signed in, on 2026-12-06 (2 messages found and delivered, as reported by the options page; the stored text was not inspected). |

The live provider pages change without notice. If capture stops (the options page shows no new deliveries), the selectors in `extension/src/adapters/index.ts` need updating. Save a page, turn it into a fixture and adjust the selectors.

## Runtime

| Component | Version tested | Status |
|---|---|---|
| Windows 11 Home | 10.0.26300 | Validated |
| .NET runtime (ASP.NET Core) | 10.0.15 | Validated (required) |
| Ollama | 0.40.21 with bge-m3, llama3.2:3b | Validated |
| Qdrant | 1.20.3 (Windows binary, user process) | Validated |
| whisper.cpp | b5907 CPU build, ggml-base.en | Validated |
| ffmpeg | n8.1 (BtbN LGPL build) | Validated |
| Windows OCR | en-US language pack | Validated |
| Windows 10 2004+ | n/a | Expected (same target framework), not tested |

## Document formats

| Format | Status |
|---|---|
| Markdown (Obsidian: frontmatter, wikilinks, embeds, tags, aliases) | Validated (543 real notes) |
| Plain text, HTML | Validated (fixtures) |
| PDF with a text layer | Validated (fixtures). Scanned PDFs without text are reported as failed, not OCR'd. |
| DOCX, XLSX | Validated (generated fixtures) |
| PNG/JPG images | Validated (Windows OCR) |
| Audio (wav/mp3/m4a, via ffmpeg) and video (mp4) | Validated (synthetic speech, generated video) |

## 2026-12-07 — Phase 1 (reliable ingestion): extension 1.1.0

Added on 2026-12-07; the sections above are left as they were.

### What changed in the capture extension

| Provider | Change | Validated |
|---|---|---|
| ChatGPT | Local chats (`chatgpt.com/c/local-chatgpt%3A<uuid>`) keep their full id `local-chatgpt:<uuid>`. Before 1.1.0 the id was cut at the colon, so every local chat was stored as one conversation `local-chatgpt` (F3). | Unit tests on the id parser and the 2026 fixtures. Live check: see the results below. |
| Claude | Messages are found by `[data-testid="user-message"]`, `[data-testid="assistant-message"]`, `.font-claude-response` and `.font-claude-message` (outermost match only); chats opened from a project (`/project/<id>/chat/<uuid>`) are recognised. Only the rendered Markdown of an answer is kept: tool rows ("Read memory"), thinking blocks, artifact cards, Copy/Retry/Edit buttons and relative timestamps ("2 minutes ago") are left out. Before 1.1.0 the timestamp text made one unchanged answer look edited every minute, so it was stored 69 times (F4). Artifacts are listed by name as "referenced, not captured". | Synthetic fixture `extension/tests/fixtures/claude-2026.html`, written from the text actually stored on 2026-12-05/06. **Not yet compared with a saved live claude.ai page**: the built-in test browser is not signed in to claude.ai. |
| Gemini | Uploaded files, images and YouTube results are recorded as references. | Synthetic fixture `gemini-media.html`. |
| All | Each turn may carry `media` (file, image, link, youtube: name and address only). Optional and backward compatible: older receivers ignore it, older extensions are still accepted. Images only the page can read (`blob:`/`data:`) are listed with a note, never as captured content. | Unit tests in the extension and the receiver. |

The receiver also ignores interface text at the start or end of a turn (relative timestamps, button labels) before deciding whether a turn changed, so an older extension no longer creates new versions from it either.

### Installing the Firefox build permanently

A Firefox add-on loaded from `about:debugging` ("Load Temporary Add-on") is removed when Firefox closes. Release and Beta Firefox install only add-ons signed by Mozilla. Two ways to keep the Mindora build installed:

**A. Sign it as an unlisted add-on (works in normal Firefox; recommended).** Unlisted add-ons are signed by Mozilla but not published on addons.mozilla.org; nobody else can find or install it.

1. Create (or sign in to) an account at addons.mozilla.org and generate API credentials under *Tools → Manage API Keys*. Keep the JWT issuer and secret in your own secret store (for example a password manager); do not put them in this repository or in Mindora's config.
2. In a normal PowerShell window:
   ```powershell
   cd C:\portfolio\Projects\Mindora\extension
   npm run build
   npx web-ext sign --source-dir dist/firefox --channel unlisted --api-key <JWT issuer> --api-secret <JWT secret> --artifacts-dir ..\artifacts\extension
   ```
   The add-on id is fixed in the manifest (`mindora-capture@mindora.local`), so later versions update the same add-on. Each signed version needs a higher `version` in `extension/package.json`.
3. Open the signed `.xpi` from `artifacts\extension` in Firefox (drag it onto a Firefox window, or *about:addons → gear → Install Add-on From File*). It stays installed across restarts.

**B. Use Firefox Developer Edition, Nightly or ESR with signature checks off.** These editions allow unsigned add-ons.

1. Open `about:config` and set `xpinstall.signatures.required` to `false`.
2. Install `artifacts\extension\mindora-capture-firefox-1.1.0.zip` (it is an XPI; renaming it to `.xpi` is optional) from *about:addons → gear → Install Add-on From File*.

Option B lowers a browser protection for every add-on in that profile, so use a separate profile for it. Normal Release Firefox ignores that setting.

After installing either way, open the add-on's options page and paste the receiver URL and token again (`mindora pair`); a new installation has empty settings.

### Chrome and Edge

Chrome and Edge load the unpacked folder `%LOCALAPPDATA%\Mindora\extension\chromium` (copied there by `scripts\install-extension.ps1`). After an update, press **Reload** on the extension in `chrome://extensions` or `edge://extensions`, then reload any open ChatGPT, Claude or Gemini tabs so the new content script runs.
