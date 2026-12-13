// Real-browser end-to-end check:
//   built extension (dist/chromium) loaded into an installed Chromium browser
//   -> synthetic fixture served at a real provider URL via request interception (no account, no network)
//   -> content script detects completion -> background queue -> running Mindora receiver (loopback)
//
// Usage: node tests/e2e/browser-e2e.mjs <receiverUrl> <token> <receiverDbPath> [browserExe]
// Exit code 0 only when the receiver confirms the captured turns.
import { chromium } from "playwright-core";
import { DatabaseSync } from "node:sqlite";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const [receiverUrl, token, dbPath, exe] = process.argv.slice(2);
const results = [];
if (!receiverUrl || !token || !dbPath) {
  console.error("usage: browser-e2e.mjs <receiverUrl> <token> <receiverDbPath> [browserExe]");
  process.exit(2);
}
const ext = join(root, "dist", "chromium");
const profile = mkdtempSync(join(tmpdir(), "mindora-e2e-"));
const log = (...a) => console.log("[e2e]", ...a);

const cases = [
  { provider: "chatgpt", url: "https://chatgpt.com/c/e2e-chatgpt-1", fixture: "chatgpt.html", expectTurns: 2 },
  { provider: "claude", url: "https://claude.ai/chat/e2e-claude-1", fixture: "claude.html", expectTurns: 3 }, // last turn is still streaming
  { provider: "gemini", url: "https://gemini.google.com/app/e2e-gemini-1", fixture: "gemini.html", expectTurns: 2 },
];

let ctx;
let failed = false;
try {
  ctx = await chromium.launchPersistentContext(profile, {
    executablePath: exe || undefined,
    channel: exe ? undefined : "msedge",
    headless: false,
    args: [`--disable-extensions-except=${ext}`, `--load-extension=${ext}`, "--no-first-run", "--no-default-browser-check", "--disable-features=DisableLoadExtensionCommandLineSwitch"],
  });
  let [sw] = ctx.serviceWorkers();
  sw ??= await ctx.waitForEvent("serviceworker", { timeout: 15000 });
  const extId = new URL(sw.url()).host;
  log("extension loaded:", extId, "browser", ctx.browser()?.version() ?? "(persistent)");

  // Configure the receiver through the real options page.
  const opts = await ctx.newPage();
  await opts.goto(`chrome-extension://${extId}/options.html`);
  await opts.fill("#receiverUrl", receiverUrl);
  await opts.fill("#token", token);
  await opts.click("#save");
  let testResult = "";
  for (let attempt = 1; attempt <= 3 && !testResult.includes("Connected"); attempt++) {
    await opts.evaluate(() => { document.querySelector("#result").textContent = ""; });
    await opts.click("#test");
    try {
      await opts.waitForFunction(() => /Connected|wrong|not reachable|answered|Invalid/.test(document.querySelector("#result")?.textContent ?? ""), null, { timeout: 10000 });
      testResult = (await opts.textContent("#result")) ?? "";
    } catch {
      testResult = "no answer within 10 s";
    }
    log(`options test connection (attempt ${attempt}):`, testResult);
  }
  if (!testResult.includes("Connected")) throw new Error("connection test failed: " + testResult);

  // Serve synthetic fixtures at provider URLs; every other request to those hosts is blocked.
  await ctx.route(/^https:\/\/(chatgpt\.com|claude\.ai|gemini\.google\.com)\//, (route) => {
    const u = new URL(route.request().url());
    const c = cases.find((x) => new URL(x.url).host === u.host && u.pathname === new URL(x.url).pathname);
    if (!c || route.request().resourceType() !== "document") return route.abort();
    return route.fulfill({ status: 200, contentType: "text/html", body: readFileSync(join(root, "tests", "fixtures", c.fixture), "utf8") });
  });

  const db = dbPath ? new DatabaseSync(dbPath, { readOnly: true }) : null;
  const stored = (id) => db.prepare("SELECT turn_index, role, complete, length(text) AS chars, code_blocks_json FROM captures WHERE conversation_id = ? ORDER BY turn_index").all(id);

  for (const c of cases) {
    const page = await ctx.newPage();
    await page.goto(c.url);
    const id = new URL(c.url).pathname.split("/").pop();
    log(`${c.provider}: page loaded, waiting for the capture to reach the receiver`);
    const deadline = Date.now() + 30000;
    let rows = [];
    while (Date.now() < deadline) {
      await page.waitForTimeout(1000);
      rows = db ? stored(id) : [];
      if (rows.length >= c.expectTurns) break;
    }
    // Give a streaming turn time to be (wrongly) sent, then re-check nothing extra arrived.
    await page.waitForTimeout(4000);
    rows = stored(id);
    log(`${c.provider}: receiver stored ${rows.length} turn(s):`, rows.map((r) => `${r.turn_index}/${r.role}/${r.chars}ch`).join(", "));
    if (rows.length !== c.expectTurns) throw new Error(`${c.provider}: expected ${c.expectTurns} stored turns, got ${rows.length}`);
    if (rows.some((r) => r.complete !== 1)) throw new Error(`${c.provider}: an incomplete turn was stored`);
    if (c.provider === "chatgpt" && !rows[1].code_blocks_json.includes("python")) throw new Error("chatgpt: code block language missing");
    results.push(`${c.provider}: ${rows.length} turns stored`);
    await page.close();
  }
  db?.close();
  log("PASS", results.join("; "));
} catch (e) {
  failed = true;
  console.error("[e2e] FAILED:", e?.message ?? e);
  try { for (const [i, p] of (ctx?.pages() ?? []).entries()) { await p.screenshot({ path: join(tmpdir(), `mindora-e2e-fail-${i}.png`) }); console.error("[e2e] screenshot", p.url(), join(tmpdir(), `mindora-e2e-fail-${i}.png`)); } } catch {}
} finally {
  await ctx?.close();
  rmSync(profile, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);