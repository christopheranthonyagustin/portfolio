// Generates the Gmail reply-triage and suggested-draft workflow (production workflow 08 and its synthetic twin).
//   node build-drafts.js [outDir]    writes the production template (placeholders, no credentials) next to this file
// workflows/build-workflows.js uses build() for the synthetic portfolio variant; a private wrapper fills in live ids.
//
// Per run: list recent inbox, sent and reply-flagged threads -> fetch each changed thread -> Decision B (reply-decision.js)
// -> flag labels -> for REPLY_REQUIRED only: Mindora search, deterministic draft, validation, drafts.create, read-back.
// Nothing is ever sent or deleted; existing drafts are never edited. Decisions and draft state live in a ledger file.
const fs = require('fs');
const path = require('path');
const ENGINE = fs.readFileSync(path.join(__dirname, 'reply-decision.js'), 'utf8');

const variants = {
  production: {
    id: 'GmailReplyTriage', file: 'gmail-reply-triage.production-template.json', name: 'Email - Gmail reply triage and suggested drafts - <account>',
    accountId: 'gmail-personal', apiBase: 'https://gmail.googleapis.com/gmail/v1/users/me',
    auth: { id: '__GMAIL_OAUTH2_CREDENTIAL_ID__', name: 'Gmail account' }, mcp: 'http://127.0.0.1:47821/v1/mcp', spool: '__SPOOL__', mode: 'live',
  },
};

function build(v) {
  let x = 0;
  const node = (name, type, typeVersion, parameters, extra = {}) => ({ id: `rt-${++x}`, name, type, typeVersion, position: [x * 200, 300], parameters, ...extra });
  const code = (name, js, extra = {}) => node(name, 'n8n-nodes-base.code', 2, { jsCode: js }, extra);
  const engine = `const E = (() => { const module = { exports: {} };\n${ENGINE}\nreturn module.exports; })();\n`;
  const auth = v.auth ? { authentication: 'predefinedCredentialType', nodeCredentialType: 'gmailOAuth2' } : {};
  const cred = v.auth ? { credentials: { gmailOAuth2: v.auth } } : {};
  const gmail = (name, method, url, extra = {}, body) => node(name, 'n8n-nodes-base.httpRequest', 4.2, {
    method, url, ...auth,
    ...(body ? { sendBody: true, specifyBody: 'json', jsonBody: body } : {}),
    options: { timeout: 30000, ...(extra.batch ? { batching: { batch: { batchSize: 5, batchInterval: 1000 } } } : {}) },
  }, { ...cred, retryOnFail: true, maxTries: 3, waitBetweenTries: 3000, ...extra.node });
  const gate = (name, expr) => node(name, 'n8n-nodes-base.if', 2.2, {
    conditions: { options: { caseSensitive: true, leftValue: '', typeValidation: 'loose', version: 2 }, combinator: 'and',
      conditions: [{ id: name, leftValue: expr, rightValue: true, operator: { type: 'boolean', operation: 'true', singleValue: true } }] },
    options: {},
  });
  const once = { executeOnce: true };
  const quiet = { onError: 'continueRegularOutput', alwaysOutputData: true };
  const config = {
    accountId: v.accountId, mode: v.mode || 'live', labelPrefix: 'Mindora',
    queries: { inbox: 'in:inbox newer_than:30d -in:chats', sent: 'in:sent newer_than:30d', flagged: 'label:mindora-reply-needed' },
    flags: { reply: 'Mindora/Reply Needed', action: 'Mindora/Action Needed', review: 'Mindora/Reply Review' },
    maxThreadsPerRun: v.maxThreadsPerRun || 30, freshDays: 30, maxAttempts: 3, recheckDraftDays: 14,
    applyLabels: true, createDrafts: true, mcp: v.mcp,
    ledger: `${v.spool}/drafts/ledger-${v.accountId}${(v.mode || 'live') === 'dry' ? '-dryrun' : ''}.json`,
  };
  const API = v.apiBase;
  const SKIP = "[{ json: { skip: true } }]";

  const nodes = [
    node('Every 10 minutes', 'n8n-nodes-base.scheduleTrigger', 1.2, { rule: { interval: [{ field: 'minutes', minutesInterval: 10 }] } }),
    node('Run now', 'n8n-nodes-base.manualTrigger', 1, {}),
    code('Config', `return [{ json: ${JSON.stringify(config, null, 1)} }];`, once),
    node('Read ledger', 'n8n-nodes-base.readWriteFile', 1, { fileSelector: config.ledger, options: {} }, { ...quiet, ...once }),
    node('Parse ledger', 'n8n-nodes-base.extractFromFile', 1, { operation: 'fromJson', binaryPropertyName: 'data', options: {} }, { ...quiet, ...once }),
    gmail('Profile', 'GET', `${API}/profile`, { node: once }),
    gmail('Labels', 'GET', `${API}/labels`, { node: once }),
    gmail('Find sent', 'GET', `${API}/messages?maxResults=1&q=in%3Asent`, { node: once }),
    gmail('Sent sample', 'GET', `={{ '${API}/messages/' + (($json.messages || [])[0] || { id: 'none' }).id + '?format=metadata&metadataHeaders=From' }}`,
      { node: { ...once, ...quiet, retryOnFail: false } }),
    gmail('Search inbox', 'GET', `={{ '${API}/messages?maxResults=100&q=' + encodeURIComponent($('Config').first().json.queries.inbox) }}`, { node: once }),
    gmail('Search sent', 'GET', `={{ '${API}/messages?maxResults=100&q=' + encodeURIComponent($('Config').first().json.queries.sent) }}`, { node: once }),
    gmail('Search flagged', 'GET', `={{ '${API}/messages?maxResults=100&q=' + encodeURIComponent($('Config').first().json.queries.flagged) }}`, { node: once }),
    code('Plan threads', [
      "const cfg = $('Config').first().json;",
      "const raw = $('Parse ledger').first().json; const rd = raw && (Array.isArray(raw.data) ? raw.data[0] : raw.data); const ledger = (rd && rd.threads) ? rd : { threads: {} };   // convertToFile writes [ledger]",
      "const now = Date.now(); const seen = new Map();",
      "for (const [src, n] of [['inbox', 'Search inbox'], ['sent', 'Search sent'], ['flagged', 'Search flagged']])",
      "  for (const m of ($(n).first().json.messages || [])) { const e = seen.get(m.threadId) || { ids: [], src: [] }; e.ids.push(m.id); if (!e.src.includes(src)) e.src.push(src); seen.set(m.threadId, e); }",
      "const sigOf = ids => [...new Set(ids)].sort().join(',');",
      "const due = [];",
      "for (const [threadId, s] of seen) {",
      "  const e = ledger.threads[threadId]; const sig = sigOf(s.ids);",
      "  const recheck = e && e.draft && e.draftState !== 'deleted' && now - Date.parse(e.draft.createdAt) < cfg.recheckDraftDays * 86400000;",
      "  const reason = !e ? 'new' : e.sig !== sig ? 'changed' : e.retry ? 'retry' : recheck ? 'draft-check' : null;",
      "  if (reason) due.push({ threadId, sig, reason, src: s.src });",
      "}",
      "for (const [threadId, e] of Object.entries(ledger.threads))",
      "  if (!seen.has(threadId) && (e.retry || (e.draft && e.draftState !== 'deleted' && now - Date.parse(e.draft.createdAt) < cfg.recheckDraftDays * 86400000))) due.push({ threadId, sig: e.sig, reason: e.retry ? 'retry' : 'draft-check', src: [] });",
      "const rank = { changed: 0, new: 1, retry: 2, 'draft-check': 3 };",
      "due.sort((a, b) => rank[a.reason] - rank[b.reason]);",
      "const take = due.slice(0, cfg.maxThreadsPerRun);",
      "return take.length ? take.map((t, i) => ({ json: { ...t, listed: seen.size, due: due.length } })) : [{ json: { skip: true, listed: seen.size, due: 0 } }];",
    ].join('\n')),
    gate('Has threads?', '={{ !$json.skip }}'),
    gmail('Get thread', 'GET', `=${API}/threads/{{ $json.threadId }}?format=full`, { batch: true, node: { onError: 'continueRegularOutput' } }),
    code('Triage', engine + [
      "const cfg = $('Config').first().json;",
      "const raw = $('Parse ledger').first().json; const rd = raw && (Array.isArray(raw.data) ? raw.data[0] : raw.data); const ledger = (rd && rd.threads) ? rd : { threads: {} };   // convertToFile writes [ledger]",
      "const me = String($('Profile').first().json.emailAddress || '').toLowerCase();",
      "const labelNames = Object.fromEntries(($('Labels').first().json.labels || []).map(l => [l.id, l.name]));",
      "const plans = $('Plan threads').all();",
      "return $input.all().map((it, i) => {",
      "  const p = plans[i].json;",
      "  if (!it.json.messages) return { json: { threadId: p.threadId, sig: p.sig, reason: p.reason, ok: false, error: String((it.json.error && it.json.error.message) || it.json.error || 'thread not returned').slice(0, 200) } };",
      "  const t = E.normalizeThread(it.json);",
      "  const d = E.decide(t, { me, labelNames, labelPrefix: cfg.labelPrefix });",
      "  const plan = d.latest ? E.planDraft(t, d, ledger.threads[p.threadId], { me, freshDays: cfg.freshDays, maxAttempts: cfg.maxAttempts }) : { action: 'none', reason: 'empty thread' };",
      "  const prompt = plan.action === 'create' ? E.buildPrompt(d, t, [], '') : null;",
      "  return { json: { threadId: p.threadId, sig: p.sig, reason: p.reason, ok: true, decision: d.decision, reasons: d.reasons, category: d.category, request: d.request,",
      "    userReplied: d.userReplied, latest: d.latest, plan, sources: prompt ? prompt.sources : null,",
      "    msgs: t.messages.filter(m => !m.labelIds.includes('DRAFT')).map(m => ({ id: m.id, labelIds: m.labelIds })) } };",
      "});",
    ].join('\n')),
    code('Missing flags', [
      "const cfg = $('Config').first().json;",
      "if (cfg.mode !== 'live' || !cfg.applyLabels) return " + SKIP + ";",
      "const have = new Set(($('Labels').first().json.labels || []).map(l => l.name));",
      "const need = new Set();",
      "for (const t of $('Triage').all().map(i => i.json)) if (t.ok) {",
      "  if (t.decision === 'REPLY_REQUIRED') need.add(cfg.flags.reply);",
      "  if (t.decision === 'ACTION_REQUIRED_NO_REPLY') need.add(cfg.flags.action);",
      "  if (t.decision === 'UNCERTAIN' || t.plan.review) need.add(cfg.flags.review);",
      "}",
      "const missing = [...need].filter(n => !have.has(n));",
      "return missing.length ? missing.map(name => ({ json: { name } })) : " + SKIP + ";",
    ].join('\n')),
    gate('Create flags?', '={{ !$json.skip }}'),
    gmail('Create flag label', 'POST', `${API}/labels`, { node: { onError: 'continueRegularOutput' } },
      "={{ JSON.stringify({ name: $json.name, labelListVisibility: 'labelShow', messageListVisibility: 'show' }) }}"),
    code('Label changes', [
      "const cfg = $('Config').first().json;",
      "if (cfg.mode !== 'live' || !cfg.applyLabels) return " + SKIP + ";",
      "const ids = Object.fromEntries(($('Labels').first().json.labels || []).map(l => [l.name, l.id]));",
      "try { for (const c of $('Create flag label').all()) if (c.json.id) ids[c.json.name] = c.json.id; } catch (e) {}",
      "const ours = [cfg.flags.reply, cfg.flags.action, cfg.flags.review].map(n => ids[n]).filter(Boolean);",
      "const ops = [];",
      "for (const t of $('Triage').all().map(i => i.json)) {",
      "  if (!t.ok || !t.latest) continue;",
      "  const want = new Set();",
      "  if (t.decision === 'REPLY_REQUIRED') want.add(ids[cfg.flags.reply]);",
      "  if (t.decision === 'ACTION_REQUIRED_NO_REPLY') want.add(ids[cfg.flags.action]);",
      "  if (t.decision === 'UNCERTAIN' || t.plan.review) want.add(ids[cfg.flags.review]);",
      "  want.delete(undefined);",
      "  for (const m of t.msgs) {",
      "    const add = m.id === t.latest.id ? [...want].filter(id => !m.labelIds.includes(id)) : [];",
      "    const remove = ours.filter(id => m.labelIds.includes(id) && !want.has(id));",
      "    if (add.length || remove.length) ops.push({ json: { threadId: t.threadId, messageId: m.id, addLabelIds: add, removeLabelIds: remove } });",
      "  }",
      "}",
      "return ops.length ? ops : " + SKIP + ";",
    ].join('\n'), once),
    gate('Labels to change?', '={{ !$json.skip }}'),
    gmail('Modify labels', 'POST', `=${API}/messages/{{ $json.messageId }}/modify`, { batch: true, node: { onError: 'continueRegularOutput' } },
      '={{ JSON.stringify({ addLabelIds: $json.addLabelIds, removeLabelIds: $json.removeLabelIds }) }}'),
    code('Labels done', "return [{ json: { phase: 'labels' } }];", once),
    code('Draft candidates', [
      "const cfg = $('Config').first().json;",
      "if (cfg.mode !== 'live' || !cfg.createDrafts) return " + SKIP + ";",
      "const c = $('Triage').all().map(i => i.json).filter(t => t.ok && t.plan.action === 'create');",
      "return c.length ? c.map(t => ({ json: { threadId: t.threadId, query: (String(t.latest.subject).replace(/^((re|fw|fwd)\\s*:\\s*)+/i, '') + ' ' + (t.latest.name || String(t.latest.fromAddr).split('@')[1] || '')).slice(0, 200) } })) : " + SKIP + ";",
    ].join('\n')),
    gate('Drafts to write?', '={{ !$json.skip }}'),
    node('Search Mindora', 'n8n-nodes-base.httpRequest', 4.2, {
      method: 'POST', url: `=${v.mcp}`, sendBody: true, specifyBody: 'json',
      jsonBody: "={{ JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'search', arguments: { query: $json.query } } }) }}",
      options: { timeout: 60000 },
    }, { onError: 'continueRegularOutput', retryOnFail: true, maxTries: 2, waitBetweenTries: 3000 }),
    code('Write drafts', engine + [
      "const owner = E.displayName(((($('Sent sample').first().json.payload || {}).headers || []).find(h => h.name.toLowerCase() === 'from') || {}).value || '');",
      "const cands = $('Draft candidates').all();",
      "const triage = Object.fromEntries($('Triage').all().map(i => [i.json.threadId, i.json]));",
      "return $input.all().map((it, i) => {",
      "  const t = triage[cands[i].json.threadId];",
      "  const ev = E.evidenceFrom(it.json, t.latest.id, t);",
      "  const body = E.composeDraft(t, owner, ev.items);",
      "  const v = E.validateDraft(body, t.sources);",
      "  const draft = { to: t.plan.to, subject: t.latest.subject, inReplyTo: t.latest.messageIdHeader, references: t.latest.references, key: t.plan.key, body: v.text };",
      "  return { json: { threadId: t.threadId, key: t.plan.key, ok: v.ok, problems: v.problems, ragOk: ev.ok, evidence: ev.items.map(e => e.path),",
      "    bodyHash: E.hash(v.text), raw: v.ok ? E.buildRaw(draft) : null } };",
      "});",
    ].join('\n')),
    code('Valid drafts', "const ok = $input.all().filter(i => i.json.ok);\nreturn ok.length ? ok.map(i => ({ json: { threadId: i.json.threadId, key: i.json.key, raw: i.json.raw } })) : " + SKIP + ";"),
    gate('Any valid?', '={{ !$json.skip }}'),
    gmail('Create draft', 'POST', `${API}/drafts`, { batch: true, node: { onError: 'continueRegularOutput', retryOnFail: false } },
      '={{ JSON.stringify({ message: { threadId: $json.threadId, raw: $json.raw } }) }}'),
    gmail('Verify draft', 'GET', `={{ '${API}/drafts/' + ($json.id || 'none') + '?format=metadata&metadataHeaders=X-Mindora-Draft&metadataHeaders=In-Reply-To' }}`,
      { batch: true, node: { onError: 'continueRegularOutput' } }),
    code('Drafts done', "return [{ json: { phase: 'drafts' } }];", once),
    code('Summarize', [
      "const cfg = $('Config').first().json;",
      "const all = n => { try { return $(n).all().map(i => i.json); } catch (e) { return []; } };",
      "const raw = $('Parse ledger').first().json; const rd = raw && (Array.isArray(raw.data) ? raw.data[0] : raw.data); const ledger = (rd && rd.threads) ? rd : { threads: {} };   // convertToFile writes [ledger]",
      "const now = new Date().toISOString();",
      "const run = { listed: ($('Plan threads').first().json.listed) || 0, due: ($('Plan threads').first().json.due) || 0, evaluated: 0, decisions: {}, draftsCreated: 0, draftFailures: 0, draftsRejected: 0,",
      "  duplicatesPrevented: 0, existingDraftsKept: 0, ragFailures: 0, gmailErrors: 0, labelChanges: 0, labelFailures: 0 };",
      "const triage = all('Triage').filter(t => t.threadId);",
      "const written = Object.fromEntries(all('Write drafts').map(w => [w.threadId, w]));",
      "const valid = all('Valid drafts').filter(v => !v.skip); const created = all('Create draft'); const verified = all('Verify draft');",
      "const made = {}; valid.forEach((v, i) => { made[v.threadId] = { c: created[i] || {}, v: verified[i] || {} }; });",
      "const mods = all('Label changes').filter(o => !o.skip); const modRes = all('Modify labels');",
      "const labelErr = new Set(); mods.forEach((o, i) => { const r = modRes[i] || {}; if (r.error || !r.id) { run.labelFailures++; labelErr.add(o.threadId); } else run.labelChanges++; });",
      "const dry = [];",
      "for (const t of triage) {",
      "  const e = ledger.threads[t.threadId] || {};",
      "  if (!t.ok) { run.gmailErrors++; e.retry = true; e.lastError = t.error; ledger.threads[t.threadId] = e; continue; }",
      "  run.evaluated++; run.decisions[t.decision] = (run.decisions[t.decision] || 0) + 1;",
      "  Object.assign(e, { sig: t.sig, latestId: t.latest ? t.latest.id : null, decision: t.decision, category: t.category, reasons: t.reasons, decidedAt: now, retry: false, review: !!t.plan.review, planReason: t.plan.reason });",
      "  delete e.lastError;",
      "  if (t.plan.existing) e.draftState = t.plan.existing.state;",
      "  if (t.plan.duplicatePrevented) run.duplicatesPrevented++;",
      "  else if (/already exists/.test(t.plan.reason || '')) run.existingDraftsKept++;",
      "  if (t.plan.action === 'create' && cfg.mode === 'live' && cfg.createDrafts) {",
      "    const w = written[t.threadId] || {}; if (w.ragOk === false) run.ragFailures++;",
      "    e.key = t.plan.key; e.evidence = w.evidence || [];",
      "    if (!w.ok) { run.draftsRejected++; e.review = true; e.planReason = 'draft failed validation: ' + (w.problems || ['not written']).join('; '); }",
      "    else {",
      "      const r = made[t.threadId] || { c: {}, v: {} };",
      "      const hdr = (((r.v.message || {}).payload || {}).headers || []).find(h => h.name.toLowerCase() === 'x-mindora-draft');",
      "      const good = r.c.id && r.v.id === r.c.id && (r.v.message || {}).threadId === t.threadId;",
      "      if (good) { run.draftsCreated++; e.attempts = 0; e.draftState = 'unchanged'; e.planReason = 'draft created and verified';",
      "        e.draft = { id: r.c.id, messageId: (r.c.message || {}).id, key: t.plan.key, bodyHash: w.bodyHash, createdAt: now, verifiedAt: now, headerKept: !!(hdr && hdr.value === t.plan.key) }; }",
      "      else { run.draftFailures++; e.attempts = (e.key === t.plan.key ? (e.attempts || 0) : 0) + 1; e.retry = e.attempts < cfg.maxAttempts; e.review = !e.retry;",
      "        e.lastError = String((r.c.error && (r.c.error.message || r.c.error)) || (r.v.error && (r.v.error.message || r.v.error)) || 'draft not verified').slice(0, 200); }",
      "    }",
      "  }",
      "  if (labelErr.has(t.threadId)) e.retry = true;",
      "  ledger.threads[t.threadId] = e;",
      "  if (cfg.mode === 'dry') { e.from = t.latest && t.latest.fromAddr; e.subject = t.latest && t.latest.subject; e.plan = t.plan.action + ': ' + t.plan.reason; e.request = t.request; }   // dry-run ledger only (local review)",
      "  if (cfg.mode === 'dry') dry.push({ threadId: t.threadId, decision: t.decision, reasons: t.reasons, category: t.category, from: t.latest && t.latest.fromAddr, subject: t.latest && t.latest.subject, plan: t.plan.action + ': ' + t.plan.reason, request: t.request });",
      "}",
      "const totals = { threads: 0, decisions: {}, draftsCreated: 0, draftsEdited: 0, draftsRemovedByOwner: 0, pendingReview: 0, retrying: 0 };",
      "for (const e of Object.values(ledger.threads)) { totals.threads++; if (e.decision) totals.decisions[e.decision] = (totals.decisions[e.decision] || 0) + 1;",
      "  if (e.draft) totals.draftsCreated++; if (e.draftState === 'edited') totals.draftsEdited++; if (e.draftState === 'deleted') totals.draftsRemovedByOwner++;",
      "  if (e.decision === 'UNCERTAIN' || e.review) totals.pendingReview++; if (e.retry) totals.retrying++; }",
      "ledger.updatedAt = now; ledger.account = cfg.accountId;",
      "const problems = run.gmailErrors + run.draftFailures + run.labelFailures + run.ragFailures;",
      "const status = { at: now, accountId: cfg.accountId, mode: cfg.mode, state: problems ? 'ATTENTION' : 'OK', run, totals };",
      "return [{ json: { ledger, status, dry } }];",
    ].join('\n')),
    code('Ledger json', "return [{ json: $('Summarize').first().json.ledger }];"),
    node('Ledger file', 'n8n-nodes-base.convertToFile', 1.1, { operation: 'toJson', mode: 'once', options: { fileName: 'ledger.json' } }),
    node('Write ledger', 'n8n-nodes-base.readWriteFile', 1, { operation: 'write', fileName: config.ledger, dataPropertyName: 'data' }),
    code('Status json', [
      "const s = $('Summarize').first().json;",
      "return s.status.mode === 'dry' ? [{ json: s.status }, { json: { at: s.status.at, threads: s.dry } }] : [{ json: s.status }];",
    ].join('\n')),
    node('Status file', 'n8n-nodes-base.convertToFile', 1.1, { operation: 'toJson', mode: 'each',
      options: { fileName: "={{ ($json.threads ? 'drafts-dryrun-' : 'drafts-status-') + $('Config').first().json.accountId + '.json' }}" } }),
    node('Write status', 'n8n-nodes-base.readWriteFile', 1, { operation: 'write', fileName: `=${v.spool}/status/{{ $binary.data.fileName }}`, dataPropertyName: 'data' }),
  ];
  const L = n => ({ node: n, type: 'main', index: 0 });
  const c = {};
  const to = (a, ...b) => { c[a] = { main: [b.map(L)] }; };
  const branch = (a, yes, no) => { c[a] = { main: [[L(yes)], [L(no)]] }; };
  to('Every 10 minutes', 'Config'); to('Run now', 'Config');
  ['Config', 'Read ledger', 'Parse ledger', 'Profile', 'Labels', 'Find sent', 'Sent sample', 'Search inbox', 'Search sent', 'Search flagged', 'Plan threads']
    .reduce((a, b) => { to(a, b); return b; });
  to('Plan threads', 'Has threads?');
  branch('Has threads?', 'Get thread', 'Summarize');
  to('Get thread', 'Triage'); to('Triage', 'Missing flags'); to('Missing flags', 'Create flags?');
  branch('Create flags?', 'Create flag label', 'Label changes'); to('Create flag label', 'Label changes');
  to('Label changes', 'Labels to change?'); branch('Labels to change?', 'Modify labels', 'Labels done'); to('Modify labels', 'Labels done');
  to('Labels done', 'Draft candidates'); to('Draft candidates', 'Drafts to write?');
  branch('Drafts to write?', 'Search Mindora', 'Drafts done');
  to('Search Mindora', 'Write drafts'); to('Write drafts', 'Valid drafts'); to('Valid drafts', 'Any valid?');
  branch('Any valid?', 'Create draft', 'Drafts done'); to('Create draft', 'Verify draft'); to('Verify draft', 'Drafts done');
  to('Drafts done', 'Summarize');
  ['Summarize', 'Ledger json', 'Ledger file', 'Write ledger', 'Status json', 'Status file', 'Write status'].reduce((a, b) => { to(a, b); return b; });
  // 'Label changes' must run once even when 'Create flag label' produced several items.
  return {
    id: v.id, name: v.name, active: false, nodes, connections: c, pinData: {},
    settings: { executionOrder: 'v1', saveDataErrorExecution: 'none', saveDataSuccessExecution: 'none', saveManualExecutions: false, callerPolicy: 'workflowsFromSameOwner' },
  };
}

if (require.main === module) {
  const out = process.argv[2] || __dirname;
  for (const v of Object.values(variants)) fs.writeFileSync(path.join(out, v.file), JSON.stringify(build(v), null, 2));
  console.log('built', Object.values(variants).map(v => v.file).join(', '));
}
module.exports = { build, variants };
