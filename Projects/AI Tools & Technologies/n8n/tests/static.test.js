// Static checks over every workflow JSON in workflows/ (templates, production templates and sanitized exports)
// and over the repository text: structure, forbidden operations, credentials, privacy settings, personal data.
//   node --test tests/static.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const repo = path.resolve(__dirname, '..');

function files(dir, pred, out = []) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    if (['.runtime', 'node_modules', '.git'].includes(e.name)) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) files(p, pred, out); else if (pred(p)) out.push(p);
  }
  return out;
}
const workflows = files(path.join(repo, 'workflows'), p => p.endsWith('.json')).map(f => ({ f: path.relative(repo, f), w: JSON.parse(fs.readFileSync(f, 'utf8')) }));

test('there are workflows in every category', () => {
  for (const d of ['orchestration', 'reliability', 'email-routing', 'calendar-ingestion', 'ai-automation', 'error-handling'])
    assert.ok(workflows.some(x => x.f.includes(path.join('workflows', d))), `no workflow in ${d}`);
});

test('every workflow is structurally valid: unique node names, connections point at existing nodes, has a trigger', () => {
  for (const { f, w } of workflows) {
    assert.ok(w.name && Array.isArray(w.nodes) && w.connections, `${f}: missing name/nodes/connections`);
    const names = w.nodes.map(n => n.name);
    assert.equal(new Set(names).size, names.length, `${f}: duplicate node names`);
    for (const [from, c] of Object.entries(w.connections)) {
      assert.ok(names.includes(from), `${f}: connection from unknown node ${from}`);
      for (const out of c.main || []) for (const l of out || []) assert.ok(names.includes(l.node), `${f}: connection to unknown node ${l.node}`);
    }
    assert.ok(w.nodes.some(n => /trigger/i.test(n.type)), `${f}: no trigger node`);
  }
});

test('no workflow can send, delete, trash or archive mail, or write to a calendar', () => {
  for (const { f, w } of workflows) for (const n of w.nodes) {
    const p = n.parameters || {}; const where = `${f} › ${n.name}`;
    if (/gmail/i.test(n.type)) assert.ok(!['send', 'reply', 'delete', 'trash', 'removeLabels'].includes(p.operation) && !(p.resource === 'draft' && p.operation === 'send'), `${where}: ${p.operation}`);
    if (/microsoftOutlook/i.test(n.type)) assert.ok(!['send', 'reply', 'delete', 'move', 'sendAndWait'].includes(p.operation), `${where}: ${p.operation}`);
    if (/googleCalendar/i.test(n.type)) assert.ok(['get', 'getAll'].includes(p.operation), `${where}: calendar write`);
    if (/httpRequest/i.test(n.type)) {
      const url = String(p.url || '');
      assert.notEqual(p.method, 'DELETE', `${where}: DELETE`);
      assert.ok(!/\/(send|trash)\b/.test(url), `${where}: send/trash URL`);
      if (/calendar\/v3/.test(url) || /calendar/i.test(String(p.nodeCredentialType || ''))) assert.ok(!p.method || p.method === 'GET', `${where}: calendar must be read-only`);
      assert.ok(!/removeLabelIds"?\s*:\s*\[\s*["']INBOX/.test(String(p.jsonBody || '')), `${where}: removes INBOX`);
    }
  }
});

test('no real credentials: only synthetic or placeholder credential references, no secrets in parameters', () => {
  for (const { f, w } of workflows) for (const n of w.nodes) {
    for (const c of Object.values(n.credentials || {})) assert.match(String(c.id), /^(Portfolio\w+|__[A-Z0-9_]+__)$/, `${f} › ${n.name}: credential id ${c.id}`);
    const p = JSON.stringify(n.parameters || {});
    assert.ok(!/(Bearer\s+[A-Za-z0-9._-]{12,}|ya29\.|refresh_token|client_secret|AKIA[0-9A-Z]{12})/.test(p), `${f} › ${n.name}: secret-like value`);
  }
});

test('calendar ingestion keeps event data out of the execution log and is read-only with a readonly scope', () => {
  const cal = workflows.filter(x => x.f.includes('calendar-ingestion'));
  assert.ok(cal.length >= 2);
  for (const { f, w } of cal) {
    assert.equal(w.settings.saveDataSuccessExecution, 'none', f); assert.equal(w.settings.saveDataErrorExecution, 'none', f);
    const fetch = w.nodes.find(n => n.name === 'Fetch events');
    assert.ok(fetch.parameters.options.pagination, `${f}: pagination`);
    assert.match(w.nodes.find(n => n.name === 'Normalize').parameters.jsCode, /private', 'confidential/);
  }
});

test('label routing verifies before reporting success and never reports an unresolved label as done', () => {
  const r = workflows.filter(x => /email-routing/.test(x.f) && x.w.nodes.some(n => n.name === 'Resolve ids'));
  assert.ok(r.length >= 1);
  for (const { f, w } of r) {
    assert.ok(w.nodes.some(n => n.name === 'All labels resolved?'), `${f}: no resolution gate`);
    assert.match(w.nodes.find(n => n.name === 'Verify applied').parameters.jsCode, /absent/, `${f}: no verification`);
  }
});

test('a node that both continues on error and always outputs data feeds a guarded Code node (no checkpoint on failure)', () => {
  let checked = 0;
  for (const { f, w } of workflows) for (const n of w.nodes) {
    if (!(n.alwaysOutputData && n.onError === 'continueErrorOutput')) continue;
    for (const l of (w.connections[n.name] && w.connections[n.name].main && w.connections[n.name].main[0]) || []) {
      const next = w.nodes.find(x => x.name === l.node);
      if (!/\.code$/.test(next.type)) continue;
      checked++;
      assert.ok(next.parameters.jsCode.includes(`$('${n.name}').all(1)`), `${f} › ${next.name}: no error-output guard for ${n.name}`);
    }
  }
  assert.ok(checked >= 5, 'expected the guard in the demo and in the exported listing workflows');
});

test('repository text holds no personal e-mail addresses (only example.test and documented service addresses)', () => {
  const allowed = /@(([a-z0-9-]+\.)*example\.test|anthropic\.com)$/i;   // example.test and its sub-domains are reserved for testing (RFC 2606)
  const text = files(repo, p => /\.(md|json|js|ps1|txt|ya?ml)$/i.test(p));
  for (const t of text) {
    const s = fs.readFileSync(t, 'utf8');
    for (const m of s.match(/[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g) || []) assert.match(m, allowed, `${path.relative(repo, t)}: ${m}`);
  }
});
