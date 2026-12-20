// Load and speed at 1,000 approved notes: proposing, approving, searching, restarting, memory and file size.
import { statSync, readdirSync } from 'node:fs'; import { join } from 'node:path'; import { execFileSync } from 'node:child_process';
import { start, fresh, save, DATA, src } from './notes-lib.mjs'; import { projects } from '../lib/facts.mjs';
const port = 3824, db = 'perf.db', N = 1000; fresh(db); let s = await start(port, db); const pm = [], am = [], sm = [];
const W = ['import', 'backup', 'sensor', 'meeting', 'report', 'queue', 'cache', 'window', 'reminder', 'ranking', 'scene', 'export'], V = ['runs', 'retries', 'waits', 'closes', 'starts', 'stores'];
const text = i => `Decision ${i}: the ${W[i % 12]} ${V[i % 6]} every ${i % 50 + 2} minutes in area ${Math.floor(i / 7)} with limit ${i * 13 % 997}.`;
const now = () => performance.now(); const pct = (a, p) => +[...a].sort((x, y) => x - y)[Math.floor(a.length * p)].toFixed(1);
for (let i = 0; i < N; i++) { let t = now(); const p = await s.A('propose', { project: projects[i % 4], text: text(i), source: src(i) }); pm.push(now() - t); t = now(); const w = (await s.R('pending')).body.pending.find(x => x.id === p.body.proposal); const r = await s.R('approve', { proposal: w.id, digest: w.digest, reviewer: 'r', separate: true }); am.push(now() - t); if (r.status !== 200) throw Error(JSON.stringify(r.body)); }
for (let i = 0; i < 200; i++) { const t = now(); await s.A('search', { project: projects[i % 4], query: `how often does the ${W[i % 12]} run in area ${i}` }); sm.push(now() - t); }
const mem = pid => +execFileSync('powershell.exe', ['-NoProfile', '-Command', `(Get-Process -Id ${pid}).WorkingSet64`], { encoding: 'utf8' }).trim();
const rss = mem(s.p.pid); await s.stop(); const t0 = now(); s = await start(port, db); const restart = now() - t0; await s.stop();
const bytes = readdirSync(DATA).filter(f => f.startsWith(db)).reduce((a, f) => a + statSync(join(DATA, f)).size, 0);
const r = { notes: N, proposeMs: [pct(pm, .5), pct(pm, .95)], approveMs: [pct(am, .5), pct(am, .95)], searchMs: [pct(sm, .5), pct(sm, .95)], restartWithAllNotesMs: Math.round(restart), memoryMB: Math.round(rss / 2 ** 20), fileBytes: bytes, bytesPerNote: Math.round(bytes / N) };
save('notes-perf', r); console.log('perf', JSON.stringify(r)); process.exit(0);
