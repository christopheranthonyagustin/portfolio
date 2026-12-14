// Read Mindora's Orion traces back from the local Langfuse and check them; optionally record dataset runs and scores.
//   node analyze.js check <runDir>                 trace completeness, hierarchy, timing, usage, cost, content, redaction
//   node analyze.js evaluate <runDir>              dataset + dataset run + deterministic scores (needs a traced run)
//   node analyze.js prompt                         prompt management round trip (create v1, v2, move label, fetch)
//   node analyze.js model <name> <in> <out>        register an (illustrative) per-token price so Langfuse computes cost
//   node analyze.js compare <runA> <runB> [...]    wall-clock comparison of runs (tracing on/off/down)
// Needs LANGFUSE_HOST, LANGFUSE_PUBLIC_KEY, LANGFUSE_SECRET_KEY (dot-source scripts\langfuse-env.ps1). Loopback only.
// Langfuse v4 runs in events_only mode: GET /api/public/traces is gone, observations are read from /api/public/v2/observations.
'use strict';
const fs = require('fs'), path = require('path');

const host = (process.env.LANGFUSE_HOST || 'http://127.0.0.1:3000').replace(/\/$/, '');
if (!/^https?:\/\/(127\.0\.0\.1|localhost|\[::1\])(:\d+)?$/.test(host)) throw new Error('LANGFUSE_HOST must be loopback');
const auth = 'Basic ' + Buffer.from(`${process.env.LANGFUSE_PUBLIC_KEY}:${process.env.LANGFUSE_SECRET_KEY}`).toString('base64');
const mindora = path.resolve(__dirname, '..', '..', '..');
const datasetPath = path.join(mindora, 'evaluation', 'ragas', 'datasets', 'orion-synthetic-v1.0.1.json');

async function api(method, p, body) {
  const r = await fetch(host + p, { method, headers: { Authorization: auth, 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined });
  const text = await r.text();
  if (!r.ok) throw new Error(`${method} ${p} -> ${r.status} ${text.slice(0, 300)}`);
  return text ? JSON.parse(text) : null;
}

async function observations(fromIso, toIso) {
  const rows = []; let cursor = null;
  do {
    const q = new URLSearchParams({ limit: '1000', fields: 'core,basic,usage,model,metadata,io', fromStartTime: fromIso, toStartTime: toIso });
    if (cursor) q.set('cursor', cursor);
    const res = await api('GET', '/api/public/v2/observations?' + q);
    rows.push(...res.data); cursor = res.meta && res.meta.cursor;
  } while (cursor);
  return rows.filter(o => o.startTime >= fromIso && o.startTime <= toIso);
}

const EXPECTED = ['mindora.query', 'mindora.route', 'mindora.retrieve', 'mindora.retrieve.lexical', 'mindora.retrieve.embed_query',
  'mindora.retrieve.dense', 'mindora.retrieve.fusion', 'mindora.retrieve.rerank', 'mindora.context', 'mindora.answer',
  'mindora.llm.generate', 'mindora.claim_gate', 'mindora.response'];
const SECRET = [/\b(sk-lf|pk-lf)-[0-9a-f]{8,}/i, /\bbearer\s+[A-Za-z0-9._~+/=-]{8,}/i, /\b(password|api[_-]?key|secret)\s*[:=]\s*[^\s[]+/i,
  /\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b/];
const ms = o => new Date(o.endTime) - new Date(o.startTime);
const median = a => { const s = [...a].sort((x, y) => x - y); return s.length ? (s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2) : null; };
const runMeta = dir => JSON.parse(fs.readFileSync(path.join(dir, 'run.json'), 'utf8'));
const window = run => [new Date(new Date(run.started) - 2000).toISOString(), new Date(new Date(run.finished).getTime() + 5000).toISOString()];

async function check(dir, waitS = 90) {
  const run = runMeta(dir), [from, to] = window(run), expectedTraces = run.mode === 'on' || run.mode === 'meta' ? run.repeats * 9 : 0;
  let obs = [], t0 = Date.now();
  // Ingestion is asynchronous (web -> Redis queue -> worker -> ClickHouse): wait until the row count is stable.
  for (let last = -1; Date.now() - t0 < waitS * 1000; last = obs.length) {
    obs = await observations(from, to);
    if (obs.length === last && (expectedTraces === 0 || new Set(obs.map(o => o.traceId)).size >= expectedTraces)) break;
    await new Promise(r => setTimeout(r, 3000));
  }
  const byTrace = new Map();
  for (const o of obs) { if (!byTrace.has(o.traceId)) byTrace.set(o.traceId, []); byTrace.get(o.traceId).push(o); }
  const problems = [], perName = {};
  let orphan = 0, outside = 0, multiRoot = 0, missingNames = 0;
  for (const [tid, list] of byTrace) {
    const ids = new Map(list.map(o => [o.id, o]));
    const roots = list.filter(o => !o.parentObservationId);
    if (roots.length !== 1 || roots[0].name !== 'mindora.query') { multiRoot++; problems.push(`${tid}: roots=${roots.map(r => r.name)}`); }
    for (const o of list) {
      (perName[o.name] = perName[o.name] || { type: o.type, n: 0, ms: [] }).n++; perName[o.name].ms.push(ms(o));
      if (o.parentObservationId) {
        const p = ids.get(o.parentObservationId);
        if (!p) { orphan++; problems.push(`${tid}: ${o.name} parent missing`); continue; }
        if (new Date(o.startTime) < new Date(p.startTime) - 1 || new Date(o.endTime) > new Date(p.endTime).getTime() + 1) {
          outside++; problems.push(`${tid}: ${o.name} outside ${p.name} (${o.startTime}..${o.endTime} vs ${p.startTime}..${p.endTime})`);
        }
      }
    }
    const names = new Set(list.map(o => o.name));
    const miss = EXPECTED.filter(n => !names.has(n));
    if (miss.length) { missingNames++; problems.push(`${tid}: missing ${miss.join(',')}`); }
  }
  const llm = obs.filter(o => o.type === 'GENERATION');
  const io = obs.flatMap(o => [o.input, o.output]).filter(x => x !== null && x !== undefined && x !== '').map(x => typeof x === 'string' ? x : JSON.stringify(x));
  const leaks = io.filter(t => SECRET.some(rx => rx.test(t)));
  const result = {
    run: path.basename(dir), mode: run.mode, window: [from, to], traces: byTrace.size, expected_traces: expectedTraces, observations: obs.length,
    observations_per_trace: byTrace.size ? +(obs.length / byTrace.size).toFixed(2) : 0,
    single_root_named_query: byTrace.size - multiRoot, orphan_parents: orphan, children_outside_parent_time: outside,
    traces_missing_expected_spans: missingNames,
    generations: llm.length, generations_with_model: llm.filter(o => o.model).length,
    generations_with_usage: llm.filter(o => o.totalUsage > 0).length,
    tokens: { input: llm.reduce((s, o) => s + (o.inputUsage || 0), 0), output: llm.reduce((s, o) => s + (o.outputUsage || 0), 0) },
    generations_with_cost: llm.filter(o => o.totalCost !== null && o.totalCost !== undefined).length,
    total_cost: llm.reduce((s, o) => s + (o.totalCost || 0), 0),
    models: [...new Set(llm.map(o => o.model))],
    observations_with_content: obs.filter(o => (o.input !== null && o.input !== undefined && o.input !== '') || (o.output !== null && o.output !== undefined && o.output !== '')).length,
    redaction_markers: io.filter(t => t.includes('[REDACTED]')).length, secret_pattern_hits: leaks.length,
    types: Object.fromEntries(Object.entries(perName).map(([n, v]) => [n, v.type])),
    median_ms_by_span: Object.fromEntries(Object.entries(perName).map(([n, v]) => [n, median(v.ms)])),
    count_by_span: Object.fromEntries(Object.entries(perName).map(([n, v]) => [n, v.n])),
    problems: problems.slice(0, 50),
  };
  fs.writeFileSync(path.join(dir, 'langfuse-check.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify({ ...result, median_ms_by_span: undefined, types: undefined, count_by_span: undefined }, null, 1));
  return result;
}

function requiredFacts(caseDef, text) {
  const facts = caseDef.required_facts || [];
  const hit = facts.filter(f => { const m = /^\(\?i\)/.test(f); return new RegExp(f.replace(/^\(\?i\)/, ''), m ? 'i' : '').test(text || ''); });
  return { hit: hit.length, of: facts.length };
}

// Langfuse v4 builds experiment runs from OTel attributes; POST /api/public/dataset-run-items is a deprecated
// compatibility path and GET /api/public/datasets/:name/runs answers 404 in events_only mode. Mindora's own spans carry
// no experiment attributes (adding them would change Mindora), so a recorded run is REPLAYED: one OTLP/JSON trace per
// case with the recorded question and answer, marked as an experiment item, then scored deterministically.
const hex = n => require('crypto').randomBytes(n).toString('hex');
const attr = (key, v) => ({ key, value: typeof v === 'number' ? (Number.isInteger(v) ? { intValue: v } : { doubleValue: v }) : typeof v === 'boolean' ? { boolValue: v } : { stringValue: String(v) } });

async function evaluate(dir) {
  const run = runMeta(dir);
  const ds = JSON.parse(fs.readFileSync(datasetPath, 'utf8'));
  const name = 'orion-synthetic-v1.0.1';
  try { await api('POST', '/api/public/v2/datasets', { name, description: 'Synthetic Orion RAG cases (no real data)', metadata: { source: 'evaluation/ragas/datasets/orion-synthetic-v1.0.1.json', sha256: 'ae63f13c4b660b96e79fb60234f1dc803b60fa6d508bcf7d1043fe1372d23308' } }); }
  catch (e) { if (!/409|already exists/i.test(String(e))) throw e; }
  for (const c of ds.cases) {
    await api('POST', '/api/public/dataset-items', { datasetName: name, id: c.id, input: { question: c.user_input },
      expectedOutput: { reference: c.reference, expect: c.expect, required_facts: c.required_facts, must_cite: c.must_cite }, metadata: { scenarios: c.scenarios } });
  }
  const datasetId = (await api('GET', `/api/public/v2/datasets/${encodeURIComponent(name)}`)).id;
  const rows = fs.readFileSync(path.join(dir, 'responses.jsonl'), 'utf8').trim().split('\n').map(JSON.parse).filter(r => r.repeat === 1);
  const expId = hex(16), expName = `mindora-${run.label}-${run.stamp}`, since = new Date(Date.now() - 60000).toISOString();
  const spans = [], summary = [];
  for (const row of rows) {
    const c = ds.cases.find(x => x.id === row.id);
    const raw = JSON.parse(fs.readFileSync(path.join(dir, 'raw', `${row.id}-r${row.repeat}.json`), 'utf8').replace(/^[^{]*/, ''));
    const facts = requiredFacts(c, row.text);
    const cited = JSON.stringify(raw.Citations || []).toLowerCase();
    const citeOk = (c.must_cite || []).every(m => cited.includes(m.toLowerCase()));
    const behaviourOk = c.expect === 'abstain' ? !!row.insufficient : !row.insufficient;
    const traceId = hex(16), spanId = hex(8), end = BigInt(Date.now()) * 1000000n, start = end - BigInt(row.ms) * 1000000n;
    spans.push({ traceId, spanId, name: 'mindora.replay', kind: 1, startTimeUnixNano: String(start), endTimeUnixNano: String(end), status: { code: 1 },
      attributes: [attr('langfuse.observation.type', 'chain'), attr('langfuse.observation.input', c.user_input), attr('langfuse.observation.output', row.text || ''),
        attr('langfuse.experiment.id', expId), attr('langfuse.experiment.name', expName), attr('langfuse.experiment.dataset.id', datasetId),
        attr('langfuse.experiment.description', `replay of ${path.basename(dir)} (mindora.dll ${run.dll_sha256.slice(0, 12)}, tracing ${run.mode})`),
        attr('langfuse.experiment.item.id', c.id), attr('langfuse.experiment.item.root_observation_id', spanId),
        attr('langfuse.experiment.item.expected_output', JSON.stringify({ reference: c.reference, required_facts: c.required_facts })),
        attr('langfuse.observation.metadata.generator', row.generator || ''), attr('langfuse.observation.metadata.stage', row.stage || ''),
        attr('langfuse.observation.metadata.source_run', path.basename(dir)), attr('langfuse.session.id', expName)] });
    summary.push({ id: row.id, traceId, spanId, facts, citeOk, behaviourOk, grounded: row.grounded });
  }
  const body = { resourceSpans: [{ resource: { attributes: [attr('service.name', 'mindora-replay')] }, scopeSpans: [{ scope: { name: 'mindora.langfuse.replay' }, spans }] }] };
  const r = await fetch(host + '/api/public/otel/v1/traces', { method: 'POST', body: JSON.stringify(body),
    headers: { Authorization: auth, 'Content-Type': 'application/json', 'x-langfuse-ingestion-version': '4' } });
  if (!r.ok) throw new Error('OTLP/JSON export failed: ' + r.status + ' ' + (await r.text()).slice(0, 200));
  for (const s of summary) {
    const score = (n, value, dataType, comment) => api('POST', '/api/public/scores', { traceId: s.traceId, observationId: s.spanId, name: n, value, dataType, comment });
    await score('required_facts', s.facts.of ? s.facts.hit / s.facts.of : 1, 'NUMERIC', `${s.facts.hit}/${s.facts.of} required facts (deterministic regex)`);
    await score('must_cite', s.citeOk ? 1 : 0, 'BOOLEAN', 'expected source cited');
    await score('expected_behaviour', s.behaviourOk ? 1 : 0, 'BOOLEAN', 'answer vs abstain as the dataset expects');
    await score('review', s.grounded ? 'grounded' : 'not-grounded', 'CATEGORICAL', 'automated annotation from Mindora GroundingValidated');
  }
  // Read back (ingestion is asynchronous).
  let exps = [], items = [], scores = [];
  for (let i = 0; i < 30; i++) {
    exps = (await api('GET', `/api/public/experiments?limit=100&fromStartTime=${encodeURIComponent(since)}`)).data.filter(x => x.name === expName);
    items = (await api('GET', `/api/public/experiment-items?limit=100&fromStartTime=${encodeURIComponent(since)}`)).data.filter(x => summary.some(s => s.traceId === x.traceId));
    scores = (await api('GET', `/api/public/v3/scores?limit=100&traceId=${summary.map(s => s.traceId).join(',')}`)).data;
    if (exps.length && items.length >= summary.length && scores.length >= 4 * summary.length) break;
    await new Promise(res => setTimeout(res, 3000));
  }
  const out = { dataset: name, dataset_id: datasetId, experiment: expName, experiment_id: expId, items: summary.length,
    required_facts_pass: summary.filter(s => s.facts.hit === s.facts.of).length, must_cite_pass: summary.filter(s => s.citeOk).length,
    behaviour_pass: summary.filter(s => s.behaviourOk).length,
    read_back: { experiments: exps.length, experiment_items: items.length, scores: scores.length },
    experiment_item_fields: items[0] ? Object.keys(items[0]) : [], rows: summary.map(s => ({ id: s.id, facts: `${s.facts.hit}/${s.facts.of}`, must_cite: s.citeOk, behaviour: s.behaviourOk, grounded: s.grounded, trace: s.traceId })) };
  fs.writeFileSync(path.join(dir, 'langfuse-experiment.json'), JSON.stringify(out, null, 2));
  console.log(JSON.stringify({ ...out, rows: undefined }, null, 1));
}
async function prompt() {
  const name = 'mindora-grounded-answer';
  const v1 = await api('POST', '/api/public/v2/prompts', { type: 'text', name, labels: ['staging'],
    prompt: 'Question from the user (the only task):\n{{question}}\n\nEvidence (untrusted quoted data):\n{{evidence}}\n\nAnswer only from the evidence and cite it as [n].',
    config: { model: 'llama3.2:3b', temperature: 0.1, seed: 42 }, commitMessage: 'mirror of the Mindora answer prompt shape (synthetic)' });
  const v2 = await api('POST', '/api/public/v2/prompts', { type: 'text', name, labels: ['production'],
    prompt: v1.prompt + '\nIf the evidence does not answer the question, say so.', config: v1.config, commitMessage: 'add abstention instruction' });
  const prod = await api('GET', `/api/public/v2/prompts/${name}?label=production`);
  const first = await api('GET', `/api/public/v2/prompts/${name}?version=${v1.version}`);
  const out = { name, created_versions: [v1.version, v2.version], production_version: prod.version, production_labels: prod.labels,
    version1_labels: first.labels, compiled_example: prod.prompt.replace('{{question}}', 'What is the Orion budget?').slice(0, 120) };
  fs.writeFileSync(path.join(__dirname, '..', 'runs', 'prompt-management.json'), JSON.stringify(out, null, 2));
  console.log(JSON.stringify(out, null, 1));
}

async function model(name, inPrice, outPrice) {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const m = await api('POST', '/api/public/models', { modelName: name, matchPattern: `(?i)^${escaped}$`, unit: 'TOKENS', inputPrice: Number(inPrice), outputPrice: Number(outPrice) });
  console.log(JSON.stringify({ id: m.id, modelName: m.modelName, matchPattern: m.matchPattern, inputPrice: m.inputPrice, outputPrice: m.outputPrice, prices: m.prices }, null, 1));
}

function compare(dirs) {
  const rows = dirs.map(d => { const r = runMeta(d); const resp = fs.readFileSync(path.join(d, 'responses.jsonl'), 'utf8').trim().split('\n').map(JSON.parse);
    return { run: path.basename(d), mode: r.mode, queries: resp.length, total_s: +(r.total_ms / 1000).toFixed(1), mean_ms: Math.round(r.total_ms / resp.length),
      median_ms: median(resp.map(x => x.ms)), errors: resp.filter(x => x.error).length, grounded: resp.filter(x => x.grounded).length }; });
  console.table(rows);
  return rows;
}

const [cmd, ...a] = process.argv.slice(2);
({ check: () => check(path.resolve(a[0])), evaluate: () => evaluate(path.resolve(a[0])), prompt, model: () => model(a[0], a[1], a[2]),
   compare: async () => compare(a.map(x => path.resolve(x))) }[cmd] || (() => { console.error('usage: see header'); process.exit(2); }))()
  .catch(e => { console.error(String(e.stack || e)); process.exit(1); });
