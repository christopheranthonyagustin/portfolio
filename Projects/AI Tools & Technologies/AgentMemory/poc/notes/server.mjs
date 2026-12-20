// Local service for reviewed notes. Start it with: node scripts/notes.mjs
// Two keys: an agent may propose, search and read; only the reviewer key may approve, discard, list proposals or delete.
import { createServer } from 'node:http'; import { timingSafeEqual } from 'node:crypto'; import { mkdirSync } from 'node:fs'; import { join } from 'node:path';
import { CACHE } from '../scripts/env.mjs'; import { projects } from '../lib/facts.mjs'; import { NoteStore, NoteError } from './store.mjs';
const { NOTES_AGENT_KEY: A, NOTES_REVIEWER_KEY: R, NOTES_PORT = '3811', NOTES_DB = 'notes.db' } = process.env; if (!A || !R || A === R || A.length < 24 || R.length < 24) throw Error('two different keys of at least 24 characters are needed'); if (!/^[\w-]+\.db$/.test(NOTES_DB)) throw Error('bad database name');
const dir = join(CACHE, 'notes-data'); mkdirSync(dir, { recursive: true }); const store = new NoteStore(join(dir, NOTES_DB), projects);
const same = (a, b) => { const x = Buffer.from(String(a)), y = Buffer.from(b); return x.length === y.length && timingSafeEqual(x, y); };
const agent = { propose: b => store.propose(b), search: ({ project, query, limit }) => store.search({ project, query, limit }), get: b => store.get(b), history: b => store.history(b) };
const reviewer = { ...agent, pending: () => ({ pending: store.pending() }), approve: b => store.approve(b), discard: b => store.discard(b), forget: b => store.forget(b) };
const HTTP = { project: 400, invalid: 400, secret: 422, flagged: 409, similar: 409, changed: 409, missing: 404, full: 429 };
const srv = createServer((req, res) => {
  const end = (code, body) => { res.writeHead(code, { 'content-type': 'application/json', 'cache-control': 'no-store' }); res.end(JSON.stringify(body)); };
  if (!['127.0.0.1:' + NOTES_PORT, 'localhost:' + NOTES_PORT].includes(req.headers.host) || req.headers.origin) return end(403, { error: 'local programs only' });
  const key = (req.headers.authorization ?? '').replace(/^Bearer /, ''), table = same(key, R) ? reviewer : same(key, A) ? agent : null; if (!table) return end(401, { error: 'key required' });
  const name = req.url.slice(1); if (req.method !== 'POST' || !Object.hasOwn(table, name)) return end(Object.hasOwn(reviewer, name) ? 403 : 404, { error: 'not allowed' });
  if (!/^application\/json/.test(req.headers['content-type'] ?? '')) return end(415, { error: 'JSON only' });
  let size = 0; const parts = []; req.on('data', d => { size += d.length; if (size <= 16384) parts.push(d); }); req.on('end', async () => {
    if (size > 16384) return end(413, { error: 'too large' }); let b; try { b = JSON.parse(Buffer.concat(parts).toString('utf8') || '{}'); } catch { return end(400, { error: 'invalid JSON' }); } if (!b || typeof b !== 'object' || Array.isArray(b)) return end(400, { error: 'an object is required' });
    try { end(200, await table[name](b)); } catch (e) { e instanceof NoteError ? end(HTTP[e.code] ?? 400, { error: e.message, code: e.code, ...e.extra }) : end(500, { error: 'internal error' }); } });
});
srv.listen(+NOTES_PORT, '127.0.0.1', () => console.log('ready on 127.0.0.1:' + NOTES_PORT)); process.on('SIGTERM', () => { store.close(); process.exit(0); });
