// Trace the Orion synthetic scenarios into a local Arize Phoenix (2026-12-14).
// node trace-orion.js <mindora.exe> [repeats] [project] [off]   (off = same run with tracing disabled, a baseline)
// Isolation: the DeepEval snapshot (hash-verified) is copied to %TEMP%; Qdrant, receiver, sync and email are off;
// tracing goes only to the loopback Phoenix collector. Ground truth is read, never written.
'use strict';
const fs = require('fs'), path = require('path'), os = require('os'), crypto = require('crypto');
const { execFileSync } = require('child_process');

const [exe, repeatsArg, projectArg] = process.argv.slice(2);
if (!exe) { console.error('usage: node trace-orion.js <mindora.exe> [repeats] [project]'); process.exit(2); }
const repeats = Number(repeatsArg || 1), project = projectArg || 'mindora-orion';
const mindora = path.resolve(__dirname, '..', '..', '..');
const de = path.join(mindora, 'evaluation', 'deepeval');
const manifest = JSON.parse(fs.readFileSync(path.join(de, 'config', 'snapshots', 'orion-synthetic-20261214.json'), 'utf8'));
const snap = path.join(de, manifest.snapshot_dir);
const datasetPath = path.join(mindora, 'evaluation', 'ragas', 'datasets', 'orion-synthetic-v1.0.1.json');
const sha = f => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex');
if (sha(datasetPath) !== 'ae63f13c4b660b96e79fb60234f1dc803b60fa6d508bcf7d1043fe1372d23308') throw new Error('dataset hash mismatch');
for (const [rel, h] of Object.entries(manifest.files_sha256)) if (sha(path.join(snap, rel)) !== h) throw new Error('snapshot hash mismatch: ' + rel);
const dataset = JSON.parse(fs.readFileSync(datasetPath, 'utf8'));

const stamp = new Date().toISOString().replace(/[-:]/g, '').replace(/\..*/, 'Z');
const work = path.join(os.tmpdir(), 'mindora-phoenix', stamp);
const out = path.join(__dirname, '..', 'runs', stamp);
fs.mkdirSync(path.join(out, 'raw'), { recursive: true });
fs.cpSync(path.join(snap, 'data'), path.join(work, 'data'), { recursive: true });
fs.cpSync(path.join(snap, 'vault'), path.join(work, 'vault'), { recursive: true });
// The snapshot files are read-only; the working copy must be writable (Mindora opens SQLite read-write).
const writable = d => { for (const e of fs.readdirSync(d, { withFileTypes: true })) { const f = path.join(d, e.name); if (e.isDirectory()) writable(f); else fs.chmodSync(f, 0o666); } };
writable(work);

const env = {
  ...process.env,
  MINDORA__DATAPATH: path.join(work, 'data'), MINDORA__VAULTPATH: path.join(work, 'vault'),
  MINDORA__Qdrant__Collection: 'mindora_phoenix_unused', MINDORA__Qdrant__BaseUrl: 'http://127.0.0.1:9', MINDORA__Qdrant__ExecutablePath: '',
  MINDORA__Receiver__Port: '47873', MINDORA__Sync__WatchEnabled: 'false', MINDORA__Email__Enabled: 'false',
  MINDORA__Observability__Enabled: process.argv[5] === 'off' ? 'false' : 'true', MINDORA__Observability__OtlpEndpoint: 'http://127.0.0.1:6006/v1/traces',
  MINDORA__Observability__ProjectName: project,
  // Synthetic Orion data only: question, passages and answer text are exported (redacted and truncated).
  MINDORA__Observability__CaptureContent: 'true',
};
const rows = [];
for (let r = 1; r <= repeats; r++) {
  for (const c of dataset.cases) {
    const t0 = Date.now();
    let raw, error = null;
    try { raw = execFileSync(exe, ['query', c.user_input, '--json'], { env, encoding: 'utf8', timeout: 300000, maxBuffer: 64e6 }); }
    catch (e) { error = String(e.message).slice(0, 300); raw = e.stdout || ''; }
    const ms = Date.now() - t0;
    fs.writeFileSync(path.join(out, 'raw', `${c.id}-r${r}.json`), raw);
    let a = null; try { a = JSON.parse(raw.slice(raw.indexOf('{'))); } catch { }
    const row = { id: c.id, repeat: r, ms, error, generator: a && a.Generator, grounded: a && a.GroundingValidated,
      insufficient: a && a.InsufficientEvidence, stage: a && a.Diagnostics && a.Diagnostics.Stage,
      overridden: a && a.Diagnostics && a.Diagnostics.OverriddenStage, text: a && a.Text };
    rows.push(row);
    console.log(`${c.id} r${r} ${ms} ms ${row.generator} grounded=${row.grounded} stage=${row.stage}${row.overridden ? ' overridden=' + row.overridden : ''}${error ? ' ERROR ' + error : ''}`);
  }
}
fs.writeFileSync(path.join(out, 'responses.jsonl'), rows.map(x => JSON.stringify(x)).join('\n') + '\n');
fs.writeFileSync(path.join(out, 'run.json'), JSON.stringify({ stamp, project, repeats, exe, exe_sha256: sha(exe),
  dll_sha256: sha(path.join(path.dirname(exe), 'mindora.dll')), dataset: path.basename(datasetPath), snapshot: manifest.snapshot_dir,
  isolation_env: Object.fromEntries(Object.entries(env).filter(([k]) => k.startsWith('MINDORA__')).map(([k, v]) => [k, v.replace(work, '%TEMP%/mindora-phoenix/' + stamp)])) }, null, 2));
fs.rmSync(work, { recursive: true, force: true });
console.log('RUN ' + stamp + ' -> ' + out);
