// Runs the expanded suite against the redaction function only. Usage: node tests/function-suite.mjs baseline|improved dev|all
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs'; import { join } from 'node:path';
import { POC, CACHE } from '../scripts/env.mjs'; import { secrets, benign } from '../lib/cases.mjs';
const [, , variant = 'baseline', which = 'all'] = process.argv;
let live, imp;
if (variant === 'baseline') { // take the shipped functions out of the installed build, unchanged
  const src = readFileSync(join(CACHE, 'app-baseline/node_modules/@agentmemory/agentmemory/dist/auth-vpeJn8Nr.mjs'), 'utf8');
  const a = src.indexOf('const PRIVATE_TAG_TOKEN_RE'), b = src.indexOf('function scrubRecord(');
  ({ live, imp } = new Function(src.slice(a, b) + ';return {live:stripPrivateData,imp:typeof stripImportData==="function"?stripImportData:null}')());
} else { const m = await import('../lib/redactor.mjs'); live = m.redact; }
const keep = c => which === 'all' || c.set === which;
const run = f => { const s = secrets.filter(keep).map(c => { const o = f(c.text); return { ...c, caught: c.needles.every(n => !o.includes(n)) }; }); const b = benign.filter(keep).map(c => ({ ...c, changed: f(c.text) !== c.text })); return { s, b }; };
const { s, b } = run(live); const n = (a, f) => a.filter(f).length;
const creds = s.filter(c => c.cat !== 'Personal data'), pii = s.filter(c => c.cat === 'Personal data');
const cats = {}; for (const c of s) { const k = cats[c.cat] ??= { caught: 0, total: 0, missed: [] }; k.total++; c.caught ? k.caught++ : k.missed.push(`${c.name} (${c.set})`); }
const sum = { variant, which, credentials: `${n(creds, c => c.caught)}/${creds.length}`, dev: `${n(creds, c => c.caught && c.set === 'dev')}/${n(creds, c => c.set === 'dev')}`, held: `${n(creds, c => c.caught && c.set === 'held')}/${n(creds, c => c.set === 'held')}`, personal: `${n(pii, c => c.caught)}/${pii.length}`, falsePositives: `${n(b, c => c.changed)}/${b.length}`, falsePositivesHeld: `${n(b, c => c.changed && c.set === 'held')}/${n(b, c => c.set === 'held')}` };
if (imp) { const r = run(imp); sum.importPathCredentials = `${n(r.s, c => c.caught && c.cat !== 'Personal data')}/${creds.length}`; sum.importPathFalsePositives = `${n(r.b, c => c.changed)}/${b.length}`; }
console.log(JSON.stringify(sum, null, 1)); for (const [k, c] of Object.entries(cats)) console.log(`${c.caught}/${c.total}`, k, c.missed.length ? '| missed: ' + c.missed.join('; ') : '');
for (const c of b.filter(c => c.changed)) console.log('FP:', c.text);
mkdirSync(join(POC, 'results'), { recursive: true }); writeFileSync(join(POC, 'results', `function-suite-${variant}-${which}.json`), JSON.stringify({ sum, cats, falsePositives: b.filter(c => c.changed).map(c => c.text) }, null, 1));
