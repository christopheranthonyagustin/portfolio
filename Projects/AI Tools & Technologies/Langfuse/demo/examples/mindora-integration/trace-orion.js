// Trace the Orion synthetic scenarios into a local, self-hosted Langfuse (2026-12-14).
// node trace-orion.js <mindora.exe> [repeats] [mode] [label]
//   mode: on   = tracing to Langfuse (default)
//         off  = same run with tracing disabled (baseline for overhead)
//         meta = tracing to Langfuse with content capture OFF (Mindora's default; metadata only)
//         down = tracing enabled but pointed at a loopback port where nothing listens (service-failure behaviour)
// Mindora is NOT changed for Langfuse: its existing optional OTLP/HTTP exporter (Observability:*) is pointed at
// Langfuse's OTel endpoint, and the OpenTelemetry .NET SDK reads the Langfuse auth header from the standard
// OTEL_EXPORTER_OTLP_HEADERS variable, which only this child process receives.
// Isolation: the DeepEval snapshot (hash-verified) is copied to %TEMP%; Qdrant, receiver, sync and email are off.
'use strict';
const fs = require('fs'), path = require('path'), os = require('os'), crypto = require('crypto');
const { execFileSync } = require('child_process');

const [exe, repeatsArg, modeArg, labelArg] = process.argv.slice(2);
if (!exe) { console.error('usage: node trace-orion.js <mindora.exe> [repeats] [on|off|meta|down] [label]'); process.exit(2); }
const repeats = Number(repeatsArg || 1), mode = modeArg || 'on', label = labelArg || mode;
if (!['on', 'off', 'meta', 'down'].includes(mode)) throw new Error('mode must be on, off, meta or down');
const host = process.env.LANGFUSE_HOST || 'http://127.0.0.1:3000';
const pk = process.env.LANGFUSE_PUBLIC_KEY, sk = process.env.LANGFUSE_SECRET_KEY;
if ((mode === 'on' || mode === 'meta') && (!pk || !sk)) throw new Error('dot-source scripts\\langfuse-env.ps1 first (LANGFUSE_PUBLIC_KEY/SECRET_KEY)');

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
const work = path.join(os.tmpdir(), 'mindora-langfuse', stamp);
const out = path.join(__dirname, '..', 'runs', stamp + '-' + label);
fs.mkdirSync(path.join(out, 'raw'), { recursive: true });
fs.cpSync(path.join(snap, 'data'), path.join(work, 'data'), { recursive: true });
fs.cpSync(path.join(snap, 'vault'), path.join(work, 'vault'), { recursive: true });
const writable = d => { for (const e of fs.readdirSync(d, { withFileTypes: true })) { const f = path.join(d, e.name); if (e.isDirectory()) writable(f); else fs.chmodSync(f, 0o666); } };
writable(work);

const endpoint = mode === 'down' ? 'http://127.0.0.1:9/api/public/otel/v1/traces' : host.replace(/\/$/, '') + '/api/public/otel/v1/traces';
const env = {
  ...process.env,
  MINDORA__DATAPATH: path.join(work, 'data'), MINDORA__VAULTPATH: path.join(work, 'vault'),
  MINDORA__Qdrant__Collection: 'mindora_langfuse_unused', MINDORA__Qdrant__BaseUrl: 'http://127.0.0.1:9', MINDORA__Qdrant__ExecutablePath: '',
  MINDORA__Receiver__Port: '47874', MINDORA__Sync__WatchEnabled: 'false', MINDORA__Email__Enabled: 'false',
  MINDORA__Observability__Enabled: mode === 'off' ? 'false' : 'true',
  MINDORA__Observability__OtlpEndpoint: endpoint,
  MINDORA__Observability__ProjectName: 'mindora-orion',
  // Synthetic Orion data only: question, passages and answer text are exported (redacted and truncated by Mindora).
  MINDORA__Observability__CaptureContent: mode === 'meta' ? 'false' : 'true',
};
if (mode !== 'off') {
  // Standard OTel variable; the value is percent-encoded per the OTel spec (the space after "Basic").
  const basic = Buffer.from(`${pk || 'x'}:${sk || 'x'}`).toString('base64');
  env.OTEL_EXPORTER_OTLP_HEADERS = `Authorization=Basic%20${basic},x-langfuse-ingestion-version=4`;
}
const t00 = new Date().toISOString();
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
      insufficient: a && a.InsufficientEvidence, stage: a && a.Diagnostics && a.Diagnostics.Stage, text: a && a.Text };
    rows.push(row);
    console.log(`${c.id} r${r} ${ms} ms ${row.generator} grounded=${row.grounded} stage=${row.stage}${error ? ' ERROR ' + error : ''}`);
  }
}
const t11 = new Date().toISOString();
fs.writeFileSync(path.join(out, 'responses.jsonl'), rows.map(x => JSON.stringify(x)).join('\n') + '\n');
const redactEnv = v => v.replace(work, '%TEMP%/mindora-langfuse/' + stamp);
fs.writeFileSync(path.join(out, 'run.json'), JSON.stringify({ stamp, label, mode, repeats, started: t00, finished: t11,
  total_ms: rows.reduce((s, x) => s + x.ms, 0), exe, exe_sha256: sha(exe), dll_sha256: sha(path.join(path.dirname(exe), 'mindora.dll')),
  dataset: path.basename(datasetPath), snapshot: manifest.snapshot_dir,
  isolation_env: Object.fromEntries(Object.entries(env).filter(([k]) => k.startsWith('MINDORA__')).map(([k, v]) => [k, redactEnv(v)])),
  otel_headers: mode === 'off' ? null : 'Authorization=Basic <redacted>,x-langfuse-ingestion-version=4' }, null, 2));
fs.rmSync(work, { recursive: true, force: true });
console.log('RUN ' + stamp + '-' + label + ' -> ' + out);
