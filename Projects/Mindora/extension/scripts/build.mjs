// Builds the extension for Chromium (Chrome, Edge, Brave) and Firefox into dist/<target>.
import { build } from "esbuild";
import { cpSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const pkg = JSON.parse(readFileSync(join(root, "package.json"), "utf8"));

const hosts = ["https://chatgpt.com/*", "https://chat.openai.com/*", "https://claude.ai/*", "https://gemini.google.com/*"];
const receiver = ["http://127.0.0.1/*", "http://localhost/*"];

function manifest(target) {
  const m = {
    manifest_version: 3,
    name: "Mindora Capture",
    short_name: "Mindora",
    version: pkg.version,
    description: "Captures your visible AI conversations and sends them only to the Mindora receiver on this computer.",
    permissions: ["storage", "alarms", "unlimitedStorage"],
    host_permissions: [...hosts, ...receiver],
    icons: { 16: "icons/icon-16.png", 32: "icons/icon-32.png", 48: "icons/icon-48.png", 128: "icons/icon-128.png" },
    action: {
      default_title: "Mindora",
      default_popup: "popup.html",
      default_icon: { 16: "icons/icon-16.png", 32: "icons/icon-32.png", 48: "icons/icon-48.png" },
    },
    options_ui: { page: "options.html", open_in_tab: true },
    content_scripts: [{ matches: hosts, js: ["content.js"], run_at: "document_idle" }],
    content_security_policy: { extension_pages: "script-src 'self'; object-src 'self'; connect-src http://127.0.0.1:* http://localhost:*" },
  };
  if (target === "firefox") {
    m.background = { scripts: ["background.js"] };
    m.browser_specific_settings = {
      gecko: {
        id: "mindora-capture@mindora.local",
        strict_min_version: "140.0",
        data_collection_permissions: { required: ["none"] },
      },
      gecko_android: { strict_min_version: "142.0" },
    };
  } else {
    m.background = { service_worker: "background.js" };
    m.minimum_chrome_version = "120";
  }
  return m;
}

for (const target of ["chromium", "firefox"]) {
  const out = join(root, "dist", target);
  rmSync(out, { recursive: true, force: true });
  mkdirSync(out, { recursive: true });
  await build({
    entryPoints: { background: "src/background.ts", content: "src/content.ts", options: "src/options.ts", popup: "src/popup.ts" },
    absWorkingDir: root,
    outdir: out,
    bundle: true,
    format: "iife",
    target: target === "firefox" ? "firefox140" : "chrome120",
    minify: false,
    sourcemap: false,
    legalComments: "none",
    logLevel: "warning",
  });
  cpSync(join(root, "static"), out, { recursive: true });
  writeFileSync(join(out, "manifest.json"), JSON.stringify(manifest(target), null, 2));
  console.log(`built ${target} -> ${out}`);
}
