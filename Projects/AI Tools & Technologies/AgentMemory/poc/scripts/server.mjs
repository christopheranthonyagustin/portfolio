// node scripts/server.mjs start|stop|status <baseline|improved> [--online]
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, openSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { cleanEnv, CACHE } from './env.mjs';
export const PORTS = { baseline: 3611, improved: 3711 };
// Fabricated local key for the PoC server only.
export const SECRET = 'poc-local-only-key-not-a-real-credential';
export const url = v => `http://127.0.0.1:${PORTS[v]}/agentmemory`;
export function serverEnv(v, opts) {
  const env = cleanEnv(v, opts); for (const k of ['APPDATA', 'LOCALAPPDATA', 'TEMP']) mkdirSync(env[k], { recursive: true });
  return { ...env, AGENTMEMORY_SECRET: SECRET, AGENTMEMORY_DATA_DIR: join(CACHE, `data-${v}`), AGENTMEMORY_ENV_FILE: join(CACHE, `home-${v}`, 'poc.env'),
    III_REST_PORT: String(PORTS[v]), III_VIEWER_PORT: String(PORTS[v] + 2), III_ENGINE_PORT: String(PORTS[v] + 46023), AGENTMEMORY_URL: `http://127.0.0.1:${PORTS[v]}`,
    AGENTMEMORY_AUTO_COMPRESS: 'false', AGENTMEMORY_INJECT_CONTEXT: 'false', CONSOLIDATION_ENABLED: 'false', ...(process.env.POC_EXTRA ? JSON.parse(process.env.POC_EXTRA) : {}) };
}
export const cli = v => join(CACHE, `app-${v}`, 'node_modules', '@agentmemory', 'agentmemory', 'dist', 'cli.mjs');
export async function live(v) { try { const r = await fetch(url(v) + '/livez', { signal: AbortSignal.timeout(2000) }); return r.ok; } catch { return false; } }
export async function start(v, opts = {}) {
  const run = join(CACHE, `run-${v}`); mkdirSync(run, { recursive: true });
  const log = openSync(join(run, 'server.log'), 'a'); const t = Date.now();
  const p = spawn(process.execPath, [cli(v), '--verbose'], { cwd: run, env: serverEnv(v, opts), detached: true, stdio: ['ignore', log, log], windowsHide: true });
  writeFileSync(join(run, 'pid'), String(p.pid)); p.unref();
  while (Date.now() - t < (opts.wait ?? 90000)) { if (await live(v)) return Date.now() - t; await new Promise(r => setTimeout(r, 300)); }
  return -1;
}
export function stop(v) { const r = spawnSync(process.execPath, [cli(v), 'stop'], { cwd: join(CACHE, `run-${v}`), env: serverEnv(v), encoding: 'utf8', timeout: 90000 }); return (r.stdout + r.stderr).trim(); }
if (process.argv[1]?.endsWith('server.mjs')) {
  const [, , cmd, v = 'baseline'] = process.argv;
  if (cmd === 'start') console.log('ready after ms:', await start(v, { online: process.argv.includes('--online') }));
  else if (cmd === 'stop') console.log(stop(v)); else console.log(await live(v));
}
