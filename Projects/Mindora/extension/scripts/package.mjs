// Zips dist/chromium and dist/firefox into ../artifacts/extension/ (run "npm run build" first).
import { execFileSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const out = join(root, "..", "artifacts", "extension");
const { version } = JSON.parse(readFileSync(join(root, "package.json"), "utf8"));
mkdirSync(out, { recursive: true });
const webExt = join(root, "node_modules", "web-ext", "bin", "web-ext.js");

for (const target of ["chromium", "firefox"]) {
  const src = join(root, "dist", target);
  if (!existsSync(join(src, "manifest.json"))) throw new Error(`dist/${target} is missing: run npm run build`);
  const name = `mindora-capture-${target}-${version}.zip`;
  execFileSync(process.execPath, [webExt, "build", "--source-dir", src, "--artifacts-dir", out, "--filename", name, "--overwrite-dest"], { stdio: "inherit" });
  console.log(`packaged ${join(out, name)}`);
}
