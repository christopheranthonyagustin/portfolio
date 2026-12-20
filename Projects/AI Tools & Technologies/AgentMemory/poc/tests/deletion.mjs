// What is left after "forget"? Unique harmless marker words stand in for sensitive content.
import { writeFileSync } from 'node:fs'; import { join } from 'node:path'; import { POC } from '../scripts/env.mjs';
const v = process.argv[2] ?? 'baseline'; process.env.POC_RUN = 'del' + Date.now().toString(36);
const { start, stop } = await import('../scripts/server.mjs'); const { client, filesOf, where, sleep } = await import('../lib/client.mjs'); console.log('start', await start(v)); const c = client(v); const out = {};
const R = async (p, b, m = 'POST') => (await c(m, p, b)).body; const P = 'del-project';
const look = async (name, word) => { const exp = await c('GET', '/export'); const f = filesOf(v); const s = await c('POST', '/smart-search', { query: word, limit: 20 }); out[name] = { word, disk: [...new Set(where(f, word))], export: exp.text.includes(word), search: s.body.results?.some(r => JSON.stringify(r).includes(word)) ?? null }; console.log(name, JSON.stringify(out[name])); };
// 1 single memory  2 corrected memory, then the current version is forgotten  3 one event  4 whole session  5 lesson made from it  6 looked up before deletion
const a = await R('/remember', { content: 'quokkaone deployment note for the staging box', project: P });
const b1 = await R('/remember', { content: 'for the synthetic staging database we agreed to use port 5433 and connection pool size forty with nightly backups tag quokkatwo', project: P }); const b2 = await R('/remember', { content: 'for the synthetic staging database we agreed to use port 5434 and connection pool size forty with nightly backups tag changed', project: P });
out.supersession = b2.memory?.supersedes; const ev = await R('/evolve', { memoryId: a.memory.id, newContent: 'replacement text without the marker word' });
const now = () => new Date().toISOString(), obs = (s, t) => R('/observe', { hookType: 'prompt_submit', sessionId: s, project: P, cwd: 'C:\\synthetic', timestamp: now(), data: { prompt: t } });
const o = await obs('del-s1', 'quokkathree appears in this prompt'); await obs('del-s1', 'second prompt stays'); await obs('del-s2', 'quokkafour appears in this prompt');
await R('/session/commit', { sha: 'feedc0de1234', sessionId: 'del-s2', message: 'quokkafour commit message' }); await R('/lessons', { content: 'quokkafour lesson drawn from the session', project: P, sourceIds: ['del-s2'] });
await R('/smart-search', { query: 'quokkafour prompt', sessionId: 'del-s1' }); await sleep(5000);
console.log('superseded', out.supersession); console.log('ids', ev.memory?.id ?? JSON.stringify(ev).slice(0, 150), o.observationId ?? JSON.stringify(o).slice(0, 150));
const f = []; f.push(await R('/forget', { memoryId: ev.memory?.id ?? a.memory.id })); f.push(await R('/forget', { memoryId: b2.memory.id })); f.push(await R('/forget', { sessionId: 'del-s1', observationIds: [o.observationId] })); f.push(await R('/forget', { sessionId: 'del-s2' }));
console.log(f.map(x => JSON.stringify(x)).join('\n')); await sleep(6000);
await look('evolved memory, current version forgotten', 'quokkaone'); await look('superseded memory, current version forgotten', 'quokkatwo'); await look('one event forgotten', 'quokkathree'); await look('session forgotten', 'quokkafour');
writeFileSync(join(POC, 'results', `deletion-${v}.json`), JSON.stringify(out, null, 1)); console.log(stop(v).slice(-60)); process.exit(0);
