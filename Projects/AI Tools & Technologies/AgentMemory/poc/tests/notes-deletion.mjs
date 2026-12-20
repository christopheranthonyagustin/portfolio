// Deletion must remove the note, its older versions and its vector from search and from the file's bytes, and survive a restart and a forced kill.
import { DatabaseSync } from 'node:sqlite'; import { join } from 'node:path'; import { randomBytes } from 'node:crypto';
import { start, fresh, add, holding, save, DATA, sleep } from './notes-lib.mjs';
const port = 3822, db = 'deletion.db'; fresh(db); let s = await start(port, db); const out = []; const t = (name, ok, got) => { out.push({ name, pass: !!ok, got }); if (!ok) console.log('FAIL', name, JSON.stringify(got)); };
for (let i = 0; i < 30; i++) await add(s, 'Mindora', `Filler decision ${i}: the ${['red', 'green', 'blue'][i % 3]} pipeline runs on day ${i}.`);
const word = () => 'Zq' + randomBytes(6).toString('hex'); const w1 = word(), w2 = word(), w3 = word();
const a = await add(s, 'Mindora', `The archive tool ${w1} compresses exports with level nine.`); const b = await add(s, 'Mindora', `The archive tool ${w2} compresses exports with level five now.`, { approve: { supersedes: a.body.id, separate: false } });
const c = await add(s, 'CareerOps', `Unrelated note ${w3} about the job board.`);
const vec = id => { const d = new DatabaseSync(join(DATA, db), { readOnly: true }); const v = Buffer.from(d.prepare('SELECT vector FROM notes WHERE id=?').get(id).vector); d.close(); return v.subarray(0, 64); };
const v1 = vec(a.body.id), v2 = vec(b.body.id); t('before: words and vectors are in the file', holding(w1).length && holding(w2).length && holding(v1).length && holding(v2).length);
const f = await s.R('forget', { id: b.body.id }); t('forget removes the note and its older version', f.body.deleted?.length === 2, f.body);
for (const [n, x] of [['current', w2], ['older', w1]]) t(`search no longer finds the ${n} version`, !(await s.A('search', { project: 'Mindora', query: `archive tool ${x} compresses exports` })).body.results.some(r => r.text.includes(x)));
t('get of the deleted note fails', (await s.A('get', { project: 'Mindora', id: b.body.id })).status === 404);
t('other notes are untouched', (await s.A('get', { project: 'CareerOps', id: c.body.id })).status === 200);
await sleep(200); const left = { text: holding(w1).concat(holding(w2)), vectors: holding(v1).concat(holding(v2)) }; t('no text or vector bytes left on disk (service running)', !left.text.length && !left.vectors.length, left);
await s.stop(); s = await start(port, db); t('still gone after restart', !(await s.A('search', { project: 'Mindora', query: 'archive tool compresses exports level' })).body.results.some(r => /archive tool/.test(r.text)));
// a deletion that was acknowledged survives a forced kill
const w4 = word(), d4 = await add(s, 'Mindora', `Kill test ${w4}: the sync job runs at noon.`); await s.R('forget', { id: d4.body.id }); s.p.kill('SIGKILL'); await new Promise(r => s.p.once('exit', r));
t('acknowledged deletion survives a forced kill (no bytes)', !holding(w4).length, holding(w4)); s = await start(port, db); t('acknowledged deletion survives a forced kill (search)', (await s.A('get', { project: 'Mindora', id: d4.body.id })).status === 404);
await s.stop(); const d = new DatabaseSync(join(DATA, db), { readOnly: true }); const ic = d.prepare('PRAGMA integrity_check').get(); d.close(); t('database intact', Object.values(ic)[0] === 'ok', ic);
save('notes-deletion', { passed: out.filter(x => x.pass).length, total: out.length, results: out }); console.log(`deletion ${out.filter(x => x.pass).length}/${out.length}`); process.exit(0);
