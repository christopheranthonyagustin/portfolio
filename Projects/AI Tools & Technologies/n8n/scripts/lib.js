// Shared settings for the portfolio scripts. Everything runs on loopback with its own n8n user folder in .runtime/,
// so it never touches another n8n installation's data. Ports: n8n 5693 (unused by the CLI), task broker 5694, mock 47990.
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { spawnSync, spawn } = require('child_process');

const repo = path.resolve(__dirname, '..');
const runtime = path.join(repo, '.runtime');
const spool = path.join(runtime, 'spool');
const mockPort = Number(process.env.MOCK_PORT || 47990);
const mockUrl = `http://127.0.0.1:${mockPort}`;

/** The folder that contains node_modules/n8n: N8N_HOME, else .runtime/n8n-app (scripts/setup.ps1 installs it there). */
function n8nHome() {
  const cands = [process.env.N8N_HOME, path.join(runtime, 'n8n-app')].filter(Boolean);
  for (const c of cands) if (fs.existsSync(path.join(c, 'node_modules', 'n8n', 'bin', 'n8n'))) return c;
  return null;
}
/** Real on-disk spelling of a path (n8n compares its allowed folder case-sensitively). */
function realCase(p) { try { return fs.realpathSync.native(p); } catch { return p; } }

function keyFile() {
  const f = path.join(runtime, 'n8n-portfolio.key');
  if (!fs.existsSync(f)) { fs.mkdirSync(runtime, { recursive: true }); fs.writeFileSync(f, crypto.randomBytes(24).toString('base64')); }
  return f;
}
function env(extra = {}) {
  fs.mkdirSync(spool, { recursive: true });
  return {
    ...process.env,
    N8N_ENCRYPTION_KEY: fs.readFileSync(keyFile(), 'utf8').trim(),      // throwaway key for this demo instance only
    N8N_USER_FOLDER: path.join(runtime, 'n8n'),
    N8N_PORT: '5693', N8N_RUNNERS_ENABLED: 'true', N8N_RUNNERS_BROKER_PORT: '5694', N8N_HOST: '127.0.0.1', N8N_LISTEN_ADDRESS: '127.0.0.1',
    N8N_RESTRICT_FILE_ACCESS_TO: realCase(spool), N8N_BLOCK_ENV_ACCESS_IN_NODE: 'true',
    N8N_DIAGNOSTICS_ENABLED: 'false', N8N_VERSION_NOTIFICATIONS_ENABLED: 'false', N8N_PERSONALIZATION_ENABLED: 'false', N8N_TEMPLATES_ENABLED: 'false',
    N8N_LOG_LEVEL: 'info', N8N_LOG_OUTPUT: 'file', N8N_LOG_FILE_LOCATION: path.join(runtime, 'logs', 'n8n-cli.log'),
    GENERIC_TIMEZONE: process.env.GENERIC_TIMEZONE || 'UTC',
    ...extra,
  };
}
/** Runs the n8n CLI (import:workflow, publish:workflow, execute ...) synchronously. */
function n8n(args, opts = {}) {
  const home = n8nHome();
  if (!home) throw new Error('n8n not found: set N8N_HOME to a folder containing node_modules/n8n, or run scripts/setup.ps1');
  fs.mkdirSync(path.join(runtime, 'logs'), { recursive: true });
  const r = spawnSync(process.execPath, [path.join(home, 'node_modules', 'n8n', 'bin', 'n8n'), ...args], { env: env(), encoding: 'utf8', timeout: opts.timeout || 300000, maxBuffer: 64 * 1024 * 1024 });
  return { code: r.status, out: (r.stdout || '') + (r.stderr || ''), error: r.error };
}
function startMock() {
  const p = spawn(process.execPath, [path.join(repo, 'examples', 'mock-services', 'mock-stack.js'), String(mockPort)], { stdio: 'ignore', detached: false });
  return p;
}
async function waitFor(url, ms = 15000) {
  const t = Date.now();
  while (Date.now() - t < ms) { try { const r = await fetch(url); if (r.ok) return true; } catch { /* not yet */ } await new Promise(r => setTimeout(r, 250)); }
  return false;
}
async function mock(pathname, body) {
  const r = await fetch(mockUrl + pathname, body ? { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) } : {});
  return r.json();
}
/** Publications still waiting in n8n's outbox (n8n 2.x table workflow_publication_outbox); -1 if unknown. */
function pendingPublications() {
  try {
    const { DatabaseSync } = require('node:sqlite');
    const db = new DatabaseSync(path.join(runtime, 'n8n', '.n8n', 'database.sqlite'), { readOnly: true });
    try { return db.prepare("select count(*) n from workflow_publication_outbox where status = 'pending'").get().n; } finally { db.close(); }
  } catch { return -1; }
}
/** n8n 2.x applies publish:workflow through a publication outbox that a running server polls (every 15 s by default).
 *  Start the server, wait until healthy and the outbox is drained (or 90 s), then stop it. */
async function applyPublications() {
  const home = n8nHome();
  const p = spawn(process.execPath, [path.join(home, 'node_modules', 'n8n', 'bin', 'n8n'), 'start'], { env: env(), stdio: 'ignore' });
  let ok = await waitFor('http://127.0.0.1:5693/healthz', 120000);
  const t = Date.now();
  while (ok && pendingPublications() !== 0 && Date.now() - t < 90000) await new Promise(r => setTimeout(r, 1000));
  if (pendingPublications() > 0) ok = false;
  await new Promise(r => setTimeout(r, 2000));
  p.kill();
  await new Promise(r => setTimeout(r, 3000));
  return ok;
}
/** Log lines written after a byte offset (the CLI logs to a file). */
function logSince(offset) { const f = path.join(runtime, 'logs', 'n8n-cli.log'); if (!fs.existsSync(f)) return ''; const b = fs.readFileSync(f); return b.subarray(Math.min(offset, b.length)).toString('utf8'); }
function logSize() { const f = path.join(runtime, 'logs', 'n8n-cli.log'); return fs.existsSync(f) ? fs.statSync(f).size : 0; }
module.exports = { applyPublications, logSince, logSize, repo, runtime, spool, mockPort, mockUrl, n8nHome, env, n8n, startMock, waitFor, mock, realCase };
