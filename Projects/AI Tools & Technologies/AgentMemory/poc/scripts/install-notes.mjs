// Installs the local embedding library and downloads two small pinned models into .cache. Everything after this runs offline.
import { spawnSync } from 'node:child_process'; import { createHash } from 'node:crypto'; import { mkdirSync, writeFileSync, existsSync, readFileSync } from 'node:fs'; import { join, dirname } from 'node:path';
import { cleanEnv, CACHE, POC } from './env.mjs';
const dir = join(CACHE, 'notes-deps'); mkdirSync(dir, { recursive: true }); const env = cleanEnv('setup', { online: true });
const r = spawnSync('npm.cmd', ['install', '--prefix', `"${dir}"`, '--ignore-scripts', '--save-exact', '@huggingface/transformers@4.3.2'], { cwd: dir, env, shell: true, encoding: 'utf8' }); console.log(r.status, r.stdout.slice(-200), r.stderr.slice(-400));
const models = { 'Xenova/all-MiniLM-L6-v2': '751bff37182d3f1213fa05d7196b954e230abad9', 'Xenova/ms-marco-MiniLM-L-6-v2': 'a09144355adeed5f58c8ed011d209bf8ee5a1fec' }; const lock = {};
await Promise.all(Object.entries(models).flatMap(([id, rev]) => ['config.json', 'tokenizer.json', 'tokenizer_config.json', 'onnx/model_quantized.onnx'].map(async f => {
  const to = join(CACHE, 'models', id, f); mkdirSync(dirname(to), { recursive: true });
  if (!existsSync(to)) { const x = await fetch(`https://huggingface.co/${id}/resolve/${rev}/${f}`); if (!x.ok) throw Error(`${id}/${f} ${x.status}`); writeFileSync(to, Buffer.from(await x.arrayBuffer())); }
  lock[`${id}@${rev.slice(0, 8)}/${f}`] = createHash('sha256').update(readFileSync(to)).digest('hex'); })));
writeFileSync(join(POC, 'notes', 'models.sha256.json'), JSON.stringify(Object.fromEntries(Object.entries(lock).sort()), null, 1)); console.log(lock);
