// Shared helpers for the reviewed-notes tests: start a service on its own port and database, wait until it answers, read its files.
import { randomBytes } from 'node:crypto'; import { rmSync, readdirSync, readFileSync, existsSync, writeFileSync } from 'node:fs'; import { join } from 'node:path'; import { request } from 'node:http';
import { CACHE, POC } from '../scripts/env.mjs'; import { launch, caller } from '../scripts/notes.mjs';
export const DATA = join(CACHE, 'notes-data'), HOME = join(CACHE, 'home-notes'); export const sleep = ms => new Promise(r => setTimeout(r, ms));
export const fresh = db => { for (const f of existsSync(DATA) ? readdirSync(DATA) : []) if (f.startsWith(db)) rmSync(join(DATA, f)); };
export async function start(port, db, keys = { agent: randomBytes(24).toString('hex'), reviewer: randomBytes(24).toString('hex') }) {
  const p = launch({ port, db, ...keys, stdio: ['ignore', 'pipe', 'pipe'] }); let log = ''; p.stdout.on('data', d => log += d); p.stderr.on('data', d => log += d);
  const A = caller(port, keys.agent), R = caller(port, keys.reviewer); const t = performance.now(); for (;;) { try { await A('get'); break; } catch { if (p.exitCode !== null) throw Error('service ended: ' + log); await sleep(100); } }
  return { p, A, R, keys, log: () => log, ms: performance.now() - t, stop: () => new Promise(r => { if (p.exitCode !== null) return r(); p.once('exit', r); p.kill(); }) };
}
export const src = (k = 'k') => ({ agent: 'test-agent', session: 'synthetic-' + k, date: '2026-12-21' });
export async function add(s, project, text, extra = {}) { const p = await s.A('propose', { project, text, source: src(), ...extra.propose }); if (p.status !== 200) return p; const w = (await s.R('pending')).body.pending.find(x => x.id === p.body.proposal); return s.R('approve', { proposal: w.id, digest: w.digest, reviewer: 'tester', separate: true, ...extra.approve }); }
export const raw = (port, path, { headers = {}, body = '{}', method = 'POST' } = {}) => new Promise((ok, no) => { const q = request({ host: '127.0.0.1', port, path, method, headers: { 'content-type': 'application/json', ...headers } }, r => { let b = ''; r.on('data', d => b += d); r.on('end', () => ok({ status: r.statusCode, body: b })); }); q.on('error', no); q.end(body); });
// every file the service could have written: its data folder and its home folder (TEMP lives in the home folder)
export const files = () => [DATA, HOME].filter(existsSync).flatMap(d => readdirSync(d, { recursive: true, withFileTypes: true }).filter(f => f.isFile()).map(f => join(f.parentPath, f.name)));
export const holding = needle => { const b = Buffer.isBuffer(needle) ? needle : Buffer.from(needle); return files().filter(f => { try { return readFileSync(f).includes(b); } catch { return false; } }).map(f => f.slice(CACHE.length + 1)); };
export const save = (name, o) => writeFileSync(join(POC, 'results', name + '.json'), JSON.stringify(o, null, 1));
