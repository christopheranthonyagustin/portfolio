// Real-browser check of the Obsidian vault settings and the toolbar popup:
//   built extension (dist/chromium) in an installed Chromium browser -> options page -> background worker
//   -> running Mindora receiver (loopback, token) -> vault check / save -> config.json
// Also: settings survive a browser restart, the extension reconnects after the Mindora runtime restarts,
// an unavailable folder is refused with a reason, and no file in the vault is changed.
//
// Usage: node tests/e2e/vault-e2e.mjs <receiverUrl> <token> <vaultPath> <altVaultPath> <mindoraExe> [msedge|chrome|<browserExe>]
import { chromium } from "playwright-core";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdtempSync, readdirSync, readFileSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const [receiverUrl, token, vault, altVault, mindoraExe, browser = "msedge"] = process.argv.slice(2);
if (!receiverUrl || !token || !vault || !altVault || !mindoraExe) {
  console.error("usage: vault-e2e.mjs <receiverUrl> <token> <vaultPath> <altVaultPath> <mindoraExe> [msedge|chrome|<browserExe>]");
  process.exit(2);
}
const ext = join(root, "dist", "chromium");
const profile = mkdtempSync(join(tmpdir(), "mindora-vault-e2e-"));
const log = (...a) => console.log("[vault-e2e]", ...a);
const results = [];
const pass = (m) => { results.push(m); log("ok:", m); };

function hashTree(dir) {
  const out = {};
  const walk = (d) => {
    for (const n of readdirSync(d)) {
      const p = join(d, n);
      if (statSync(p).isDirectory()) walk(p);
      else out[relative(dir, p)] = createHash("sha256").update(readFileSync(p)).digest("hex");
    }
  };
  walk(dir);
  return out;
}

// Opens the browser with the extension and returns { ctx, id, close }. Edge (and unbranded Chromium) accept
// --load-extension. Google Chrome 137+ ignores that switch, so Chrome is started with a DevTools port and the
// extension is loaded with the DevTools command Extensions.loadUnpacked (the same unpacked load as the UI button).
// Both keep the profile folder, so a second open() is a real browser restart with the same stored settings.
async function open() {
  if (browser !== "chrome") {
    const ctx = await chromium.launchPersistentContext(profile, {
      ...(browser === "msedge" ? { channel: "msedge" } : { executablePath: browser }),
      headless: false,
      args: [`--disable-extensions-except=${ext}`, `--load-extension=${ext}`, "--no-first-run", "--no-default-browser-check", "--disable-features=DisableLoadExtensionCommandLineSwitch"],
    });
    let [sw] = ctx.serviceWorkers();
    sw ??= await ctx.waitForEvent("serviceworker", { timeout: 15000 });
    return { ctx, id: new URL(sw.url()).host, close: () => ctx.close() };
  }
  const exe = process.env.CHROME_EXE ?? "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
  const port = 9333;
  const proc = spawn(exe, [`--remote-debugging-port=${port}`, "--enable-unsafe-extension-debugging", `--user-data-dir=${profile}`, "--no-first-run", "--no-default-browser-check", "about:blank"], { stdio: "ignore" });
  for (let i = 0; i < 60; i++) {
    try { await fetch(`http://127.0.0.1:${port}/json/version`); break; } catch { await new Promise((r) => setTimeout(r, 500)); }
  }
  const b = await chromium.connectOverCDP(`http://127.0.0.1:${port}`);
  const cdp = await b.newBrowserCDPSession();
  const { id } = await cdp.send("Extensions.loadUnpacked", { path: ext });
  const ctx = b.contexts()[0];
  return {
    ctx, id,
    close: async () => {
      await b.close().catch(() => {});
      proc.kill();
      await new Promise((r) => setTimeout(r, 1500)); // let Chrome release the profile
    },
  };
}

async function waitText(page, sel, re, timeout = 15000) {
  await page.waitForFunction(([s, src]) => new RegExp(src).test(document.querySelector(s)?.textContent ?? ""), [sel, re.source], { timeout });
  return (await page.textContent(sel)) ?? "";
}

async function health() {
  try { return (await fetch(new URL("/v1/health", receiverUrl))).ok; } catch { return false; }
}

const before = { vault: hashTree(vault), alt: hashTree(altVault) };
let ctx;
let session;
let runtime;
let failed = false;
try {
  // 1. Install, pair and read the vault the runtime uses.
  session = await open();
  ctx = session.ctx;
  let id = session.id;
  log("extension loaded:", id, "in", browser, ctx.browser()?.version() ?? "");
  let opts = await ctx.newPage();
  await opts.goto(`chrome-extension://${id}/options.html`);
  await opts.fill("#receiverUrl", receiverUrl);
  await opts.fill("#token", token);
  await opts.click("#save");
  await opts.click("#vaultRefresh");
  const active = await waitText(opts, "#vaultActive", /[A-Za-z]:\\/);
  if (active.toLowerCase() !== vault.toLowerCase().replace(/\\$/, "")) throw new Error(`vault in use: expected ${vault}, saw ${active}`);
  const state = await waitText(opts, "#vaultState", /Obsidian vault found|Folder readable|not|refused/);
  if (!/Obsidian vault found/.test(state)) throw new Error("vault state: " + state);
  pass(`options page shows the vault in use: ${active} (${state})`);

  // 2. An unavailable folder is refused with a reason.
  await opts.fill("#vaultPath", "Z:\\no-such-drive\\vault");
  await opts.click("#vaultCheck");
  const bad = await waitText(opts, "#vaultResult", /does not exist|cannot be reached|not valid/);
  if ((await opts.getAttribute("#vaultResult", "class")) !== "err") throw new Error("invalid folder not shown as an error");
  pass(`unavailable folder refused: ${bad}`);
  await opts.fill("#vaultPath", "relative\\path");
  await opts.click("#vaultSave");
  const rel = await waitText(opts, "#vaultResult", /full path/);
  pass(`relative path not saved: ${rel}`);

  // 3. Choose another existing vault: saved in Mindora's config.json, applied after a runtime restart.
  await opts.fill("#vaultPath", altVault);
  await opts.click("#vaultCheck");
  pass(`alternative vault check: ${await waitText(opts, "#vaultResult", /Obsidian vault found|Folder readable/)}`);
  await opts.click("#vaultSave");
  const saved = await waitText(opts, "#vaultResult", /Saved/);
  pass(`alternative vault saved: ${saved}`);
  await opts.click("#vaultRefresh");
  const configured = await waitText(opts, "#vaultConfigured", /[A-Za-z]:\\/);
  if (configured.toLowerCase() !== altVault.toLowerCase().replace(/\\$/, "")) throw new Error("configured vault not shown: " + configured);
  const notice = await waitText(opts, "#vaultNotice", /Restart Mindora/);
  pass(`pending change explained: ${notice}`);

  // 4. Popup opens and talks to the runtime.
  const popup = await ctx.newPage();
  await popup.goto(`chrome-extension://${id}/popup.html`);
  pass(`popup: ${await waitText(popup, "#conn", /Connected|not running|refused/)} / ${await waitText(popup, "#vault", /:|Unknown/)}`);
  if (!/Connected/.test(await popup.textContent("#conn"))) throw new Error("popup not connected");

  // 5. Browser restart: settings persist.
  await session.close();
  session = await open();
  ctx = session.ctx;
  id = session.id;
  opts = await ctx.newPage();
  await opts.goto(`chrome-extension://${id}/options.html`);
  await opts.waitForFunction(() => document.querySelector("#token")?.value?.length > 0, null, { timeout: 10000 });
  if ((await opts.inputValue("#receiverUrl")) !== receiverUrl) throw new Error("receiver URL lost after browser restart");
  pass(`after browser restart the vault still reads: ${await waitText(opts, "#vaultActive", /[A-Za-z]:\\/)}`);

  // 6. Runtime restart: stop Mindora, see the error, start it again, see the reconnection.
  const stop = spawn(mindoraExe, ["stop"], { stdio: "ignore" });
  await new Promise((r) => stop.on("exit", r));
  for (let i = 0; i < 40 && (await health()); i++) await new Promise((r) => setTimeout(r, 500));
  if (await health()) throw new Error("runtime did not stop");
  await opts.click("#vaultRefresh");
  pass(`runtime stopped: ${await waitText(opts, "#vaultState", /not running|not reachable/)}`);
  runtime = spawn(mindoraExe, ["run"], { stdio: "ignore", windowsHide: true });
  for (let i = 0; i < 60 && !(await health()); i++) await new Promise((r) => setTimeout(r, 500));
  if (!(await health())) throw new Error("runtime did not come back");
  await opts.click("#vaultRefresh");
  const nowActive = await waitText(opts, "#vaultActive", /[A-Za-z]:\\/);
  pass(`runtime restarted, reconnected: ${await waitText(opts, "#vaultState", /Obsidian vault found|Folder readable/)} (in use: ${nowActive})`);
  if (nowActive.toLowerCase() !== altVault.toLowerCase().replace(/\\$/, "")) throw new Error(`after restart Mindora should use ${altVault}, uses ${nowActive}`);
  if (!(await opts.isHidden("#vaultNotice"))) throw new Error("restart notice still shown after the switch");
  pass("saved vault applied after the runtime restart; no pending-change notice");

  // 7. No vault file changed.
  const after = { vault: hashTree(vault), alt: hashTree(altVault) };
  if (JSON.stringify(after) !== JSON.stringify(before)) throw new Error("a vault file was created or changed");
  pass(`vault files unchanged (${Object.keys(before.vault).length} + ${Object.keys(before.alt).length} files hashed)`);
  log("PASS", results.length, "checks");
} catch (e) {
  failed = true;
  console.error("[vault-e2e] FAILED:", e?.message ?? e);
  try { for (const [i, p] of (ctx?.pages() ?? []).entries()) { const f = join(tmpdir(), `mindora-vault-e2e-fail-${i}.png`); await p.screenshot({ path: f }); console.error("[vault-e2e] screenshot", p.url(), f); } } catch {}
} finally {
  await session?.close().catch(() => {});
  runtime?.kill();
  rmSync(profile, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);
