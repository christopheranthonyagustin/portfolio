// LIVE check against chatgpt.com (signed out, no account): loads the built extension into Edge, asks one question,
// and verifies the turns reach a receiver. Run through scripts/test-extension-e2e.ps1 -Live (temporary receiver).
// Usage: node tests/e2e/live-chatgpt-e2e.mjs <receiverUrl> <token> <receiverDbPath>
import { chromium } from "playwright-core";
import { DatabaseSync } from "node:sqlite";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..", "..");
const [receiverUrl, token, dbPath] = process.argv.slice(2);
const ext = join(root, "dist", "chromium");
const profile = mkdtempSync(join(tmpdir(), "mindora-live-"));
const log = (...a) => console.log("[live]", ...a);
let ctx;
let ok = false;
try {
  ctx = await chromium.launchPersistentContext(profile, {
    channel: "msedge",
    headless: false,
    args: [`--disable-extensions-except=${ext}`, `--load-extension=${ext}`, "--no-first-run"],
  });
  let [sw] = ctx.serviceWorkers();
  sw ??= await ctx.waitForEvent("serviceworker", { timeout: 15000 });
  const opts = await ctx.newPage();
  await opts.goto(`chrome-extension://${new URL(sw.url()).host}/options.html`);
  await opts.fill("#receiverUrl", receiverUrl);
  await opts.fill("#token", token);
  await opts.click("#save");

  const page = await ctx.newPage();
  await page.goto("https://chatgpt.com/", { waitUntil: "domcontentloaded" });
  await page.waitForTimeout(5000);
  const box = page.locator("#prompt-textarea, [contenteditable=true], textarea").first();
  await box.click();
  await page.keyboard.type("In two sentences, what is SQLite WAL mode? Then show a one-line python code block that prints hi.");
  await page.keyboard.press("Enter");
  log("question sent; waiting for the answer and the capture");

  const db = new DatabaseSync(dbPath, { readOnly: true });
  const deadline = Date.now() + 90000;
  let rows = [];
  while (Date.now() < deadline) {
    await page.waitForTimeout(2000);
    rows = db.prepare("SELECT conversation_id, turn_index, role, complete, length(text) AS chars, substr(text,1,80) AS head, code_blocks_json FROM captures ORDER BY turn_index").all();
    if (rows.some((r) => r.role === "assistant")) break;
  }
  log("url:", page.url());
  for (const r of rows) log(`${r.turn_index}/${r.role} complete=${r.complete} ${r.chars}ch: ${JSON.stringify(r.head)} code=${r.code_blocks_json}`);
  const status = await opts.evaluate(() => chrome.runtime.sendMessage({ type: "status" }));
  log("queue:", JSON.stringify(status));
  ok = rows.some((r) => r.role === "user") && rows.some((r) => r.role === "assistant" && r.chars > 40);
  db.close();
} catch (e) {
  console.error("[live] FAILED:", e?.message ?? e);
} finally {
  await ctx?.close();
  rmSync(profile, { recursive: true, force: true });
}
log(ok ? "PASS" : "FAIL");
process.exit(ok ? 0 : 1);
