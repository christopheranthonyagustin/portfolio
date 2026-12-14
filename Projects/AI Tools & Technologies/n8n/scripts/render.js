// Renders the workflow templates for this machine into .runtime/workflows and writes the synthetic intake credential.
//   node scripts/render.js [--llm ollama]      (default: no model; the AI demo then uses its deterministic fallback)
// Production templates (*.production-template.json) and the sanitized exports under workflows/*/exports are not rendered.
const fs = require('fs');
const path = require('path');
const { repo, runtime, spool, mockUrl, realCase } = require('./lib');

const llm = process.argv.includes('--llm') ? process.argv[process.argv.indexOf('--llm') + 1] : 'none';
const llmUrl = llm === 'ollama' ? (process.env.OLLAMA_URL || 'http://127.0.0.1:11434') + '/api/chat' : `${mockUrl}/llm-disabled`;
fs.mkdirSync(spool, { recursive: true });
const spoolPath = realCase(spool).replace(/\\/g, '/');
const src = path.join(repo, 'workflows');
const dst = path.join(runtime, 'workflows');
fs.rmSync(dst, { recursive: true, force: true });
const done = [];
(function walk(d) {
  for (const e of fs.readdirSync(d, { withFileTypes: true })) {
    const p = path.join(d, e.name);
    if (e.isDirectory()) { if (e.name !== 'exports') walk(p); continue; }
    if (!e.name.endsWith('.json') || e.name.includes('production-template')) continue;
    const text = fs.readFileSync(p, 'utf8').split('__MOCK__').join(mockUrl).split('__SPOOL__').join(spoolPath)
      .split('__LLM_URL__').join(llmUrl).split('__LLM_PROVIDER__').join(llm === 'ollama' ? 'ollama' : 'none');
    const out = path.join(dst, path.relative(src, p));
    fs.mkdirSync(path.dirname(out), { recursive: true });
    fs.writeFileSync(out, text);
    done.push(path.relative(src, p));
  }
})(src);
for (const d of ['results', 'incidents', 'ai/audit', 'calendar', 'status', 'drafts']) fs.mkdirSync(path.join(spool, d), { recursive: true });
// Synthetic bearer token for the mock intake service (examples/mock-services/mock-stack.js); not a secret.
fs.writeFileSync(path.join(runtime, 'credentials.json'), JSON.stringify([{ id: 'PortfolioMockTok', name: 'Mock intake token (synthetic)', type: 'httpHeaderAuth',
  data: { name: 'Authorization', value: 'Bearer ' + (process.env.MOCK_TOKEN || 'portfolio-demo-token') } }], null, 2));
console.log(`rendered ${done.length} workflows into ${dst} (spool ${spoolPath}, llm ${llm})`);
