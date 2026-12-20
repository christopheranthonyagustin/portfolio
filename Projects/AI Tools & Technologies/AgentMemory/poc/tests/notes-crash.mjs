// Three forced kills while approvals and deletions are running. Every acknowledged approval must be there afterwards, every acknowledged deletion gone.
import { DatabaseSync } from 'node:sqlite'; import { join } from 'node:path'; import { start, fresh, add, save, DATA, sleep } from './notes-lib.mjs';
const port = 3823, db = 'crash.db'; fresh(db); const kept = new Set(), gone = new Set(); const rounds = [];
for (let round = 0; round < 3; round++) {
  const s = await start(port, db); let stop = false; const work = (async () => { for (let i = 0; !stop; i++) { try { const r = await add(s, 'Jarvis Home', `Round ${round} decision ${i}: zone ${i % 7} heats to ${18 + i % 5} degrees.`); if (r.status === 200) { kept.add(r.body.id); if (i % 4 === 3) { const f = await s.R('forget', { id: r.body.id }); if (f.status === 200) { kept.delete(r.body.id); gone.add(r.body.id); } } } } catch { break; } } })();
  await sleep(2500 + round * 700); s.p.kill('SIGKILL'); stop = true; await work; await new Promise(r => s.p.exitCode !== null ? r() : s.p.once('exit', r));
  const d = new DatabaseSync(join(DATA, db), { readOnly: true }); const ids = new Set(d.prepare('SELECT id FROM notes').all().map(r => r.id)); const ic = Object.values(d.prepare('PRAGMA integrity_check').get())[0]; d.close();
  rounds.push({ round, acknowledgedKept: kept.size, missing: [...kept].filter(x => !ids.has(x)).length, deletedButPresent: [...gone].filter(x => ids.has(x)).length, unacknowledgedExtra: [...ids].filter(x => !kept.has(x)).length, integrity: ic }); }
const s = await start(port, db); const served = (await s.A('search', { project: 'Jarvis Home', query: 'which zone heats to 20 degrees' })).body.evidence; await s.stop();
const pass = rounds.every(r => !r.missing && !r.deletedButPresent && r.integrity === 'ok') && served; save('notes-crash', { pass, rounds, searchAfter: served }); console.log('crash', pass ? 'PASS' : 'FAIL', JSON.stringify(rounds)); process.exit(0);
