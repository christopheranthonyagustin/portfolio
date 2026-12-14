// One local process that stands in for every external system the portfolio workflows talk to.
// Synthetic data only (example.test). Loopback only. No dependencies beyond Node.js 18+.
//
//   node mock-stack.js [port]            default 47990
//
//   /calendar/v3/...   Google Calendar API v3 events.list (pagination, sync tokens, 410 on expired token, 429 injection)
//   /gmail/v1/...      Gmail API subset: labels.list, labels.create, labels.get, messages.get, messages.modify
//   /gmail2/v1/...     a second Gmail mailbox with whole conversations: profile, threads.get, messages.list (q), drafts.create/get
//   /mindora/v1/...    a knowledge-intake service shaped like Mindora: records (idempotent, revisions), email label actions
//   /mindora-mcp/v1/mcp  the knowledge system's search tool (JSON-RPC tools/call search), synthetic notes
//   /chaos/...         an endpoint that fails N times before succeeding (retry demos)
//   /actions/...       "simulated business actions" for the AI automation demo (recorded, never executed anywhere)
//   /__state, /__mutate, /__reset    test control
const http = require('http');
const crypto = require('crypto');
const port = Number(process.argv[2] || process.env.MOCK_PORT || 47990);
const TOKEN = process.env.MOCK_TOKEN || 'portfolio-demo-token';   // bearer token for /mindora (synthetic, not a secret)

let S;
function reset() {
  S = {
    seq: 0, minValidSeq: 0, failNext: [], requests: [],
    cal: {},                                   // calendarId -> Map(id -> {event, seq})
    labels: new Map([['INBOX', { id: 'INBOX', name: 'INBOX', type: 'system' }], ['Label_1', { id: 'Label_1', name: 'Work', type: 'user' }], ['Label_2', { id: 'Label_2', name: 'Personal', type: 'user' }]]),
    nextLabel: 3, messages: new Map(), modifyCalls: 0,
    records: [], actions: [], chaos: {}, simulated: [],
  };
  seedCalendar(); seedMail(); seedBox();
}
const day = n => new Date(Date.now() + n * 86400000);
const at = (n, h, m = 0) => { const d = day(n); d.setUTCHours(h, m, 0, 0); return d.toISOString(); };
function putEvent(cal, ev) {
  S.seq++;
  const m = S.cal[cal] ||= new Map();
  const prev = m.get(ev.id);
  const e = { kind: 'calendar#event', etag: `"e${S.seq}"`, created: prev ? prev.event.created : new Date().toISOString(), ...(prev ? prev.event : {}), ...ev,
    updated: new Date(Date.now() + S.seq).toISOString(), sequence: prev ? (prev.event.sequence || 0) + 1 : 0 };
  e.iCalUID ||= `${e.id}@synthetic.example.test`;
  e.htmlLink ||= `https://calendar.example.test/event?eid=${encodeURIComponent(e.id)}`;
  m.set(ev.id, { event: e, seq: S.seq });
  return e;
}
function seedCalendar() {
  const me = { email: 'owner@example.test', self: true };
  putEvent('primary', { id: 'evt-standup', status: 'confirmed', summary: 'Team stand-up', description: 'Daily sync about the <b>Atlas</b> project.', location: 'Room 4B',
    start: { dateTime: at(-20, 1), timeZone: 'Asia/Manila' }, end: { dateTime: at(-20, 1, 15), timeZone: 'Asia/Manila' }, recurrence: ['RRULE:FREQ=WEEKLY;BYDAY=MO,WE,FR;COUNT=30'],
    organizer: me, attendees: [{ ...me, responseStatus: 'accepted' }, { email: 'dev1@example.test', responseStatus: 'accepted' }] });
  putEvent('primary', { id: 'evt-review', status: 'confirmed', summary: 'Quarterly review', description: 'Review OKRs.', start: { dateTime: at(5, 6) }, end: { dateTime: at(5, 7) },
    organizer: { email: 'lead@example.test' }, attendees: [{ ...me, responseStatus: 'needsAction' }, { email: 'room-1@resource.example.test', resource: true }] });
  putEvent('primary', { id: 'evt-holiday', status: 'confirmed', summary: 'Public holiday', start: { date: day(10).toISOString().slice(0, 10) }, end: { date: day(11).toISOString().slice(0, 10) }, organizer: me });
  putEvent('primary', { id: 'evt-private', status: 'confirmed', visibility: 'private', summary: 'Private appointment', description: 'PRIVATE-DETAIL-MUST-NOT-LEAK', start: { dateTime: at(3, 2) }, end: { dateTime: at(3, 3) }, organizer: me });
  putEvent('primary', { id: 'evt-excluded', status: 'confirmed', summary: 'Excluded event', description: 'Not for the knowledge base #no-mindora', start: { dateTime: at(2, 2) }, end: { dateTime: at(2, 3) }, organizer: me });
  putEvent('primary', { id: 'evt-cancelled-early', status: 'cancelled', summary: 'Cancelled before first import', start: { dateTime: at(1, 2) }, end: { dateTime: at(1, 3) } });
  for (let i = 0; i < 5; i++) putEvent('team@example.test', { id: `evt-team-${i}`, status: 'confirmed', summary: `Team item ${i}`, start: { dateTime: at(i - 2, 3) }, end: { dateTime: at(i - 2, 4) }, organizer: { email: 'team@example.test' } });
}
function seedMail() {
  const msgs = [
    ['m-work-1', 'Work', 'Project Updates'], ['m-work-2', 'Work', 'Meetings'], ['m-news-1', 'Reference', 'Newsletters'],
    ['m-job-1', 'Job Applications', 'LinkedIn'], ['m-fin-1', 'Finance', 'Payments'], ['m-personal-1', 'Personal', 'General'],
  ];
  msgs.forEach(([id, cat, sub], i) => {
    S.messages.set(id, { id, threadId: 't-' + id, labelIds: ['INBOX', 'UNREAD'] });
    const add = [`Mindora/${cat}/${sub}`].concat(i === 0 ? ['Mindora/Reply Needed'] : []);
    S.actions.push({ id: i + 1, kind: 'label', status: 'pending', attempts: 0, claimedUntil: 0, payload: { provider: 'gmail', accountId: 'demo-gmail', messageId: id, add, remove: [], markRead: false }, result: null, error: null });
  });
  // An action for a message that does not exist: must end as a reported failure, never as "done".
  S.actions.push({ id: 7, kind: 'label', status: 'pending', attempts: 0, claimedUntil: 0, payload: { provider: 'gmail', accountId: 'demo-gmail', messageId: 'm-missing', add: ['Mindora/Other/Needs Review'], remove: [], markRead: false }, result: null, error: null });
}
// ---- second mailbox: whole conversations for the reply-triage workflow
const b64u = s => Buffer.from(s, 'utf8').toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
function boxMsg(threadId, o) {
  const B = S.box; const id = o.id || `bm-${++B.seq}`;
  const headers = [['From', o.from], ['To', o.to || 'owner@example.test'], ['Subject', o.subject], ['Message-ID', `<${id}@mail.example.test>`], ...Object.entries(o.headers || {})].map(([name, value]) => ({ name, value }));
  const msg = { id, threadId, labelIds: o.labels || ['INBOX'], internalDate: String(o.date || Date.now() - 3600000 * (20 - B.seq)), payload: { mimeType: 'text/plain', headers, body: { data: b64u(o.text) } } };
  B.messages.set(id, msg);
  return msg;
}
function seedBox() {
  S.box = { seq: 0, messages: new Map(), drafts: new Map(), nextDraft: 1, mcpCalls: 0, created: 0,
    labels: new Map([['INBOX', { id: 'INBOX', name: 'INBOX', type: 'system' }], ['SENT', { id: 'SENT', name: 'SENT', type: 'system' }], ['DRAFT', { id: 'DRAFT', name: 'DRAFT', type: 'system' }],
      ['CATEGORY_PROMOTIONS', { id: 'CATEGORY_PROMOTIONS', name: 'CATEGORY_PROMOTIONS', type: 'system' }],
      ['Label_RN', { id: 'Label_RN', name: 'Mindora/Reply Needed', type: 'user' }], ['Label_WM', { id: 'Label_WM', name: 'Mindora/Work/Meetings', type: 'user' }]]), nextLabel: 1 };
  boxMsg('t-ask', { from: 'Lee Santos <lee@hr.example.test>', subject: 'Interview for the Solutions Architect role', labels: ['INBOX', 'Label_WM', 'Label_RN'],
    text: 'Hi,\nThank you for applying. Could you provide three time slots for a one hour online interview?\nRegards,\nLee' });
  boxMsg('t-promo', { from: 'Deals <offers@mktg.shop.example.test>', subject: 'Year-end sale: 40% off', labels: ['INBOX', 'CATEGORY_PROMOTIONS', 'Label_RN'],
    headers: { 'List-Unsubscribe': '<mailto:u@shop.example.test>' }, text: 'Would you like to save more? Shop now, limited time offer!' });
  boxMsg('t-alert', { from: 'Accounts <no-reply@accounts.example.test>', subject: 'Security alert', text: 'We noticed a new sign-in to your account. If this was not you, please secure your account.' });
  boxMsg('t-replied', { from: 'Sam Reyes <sam@client.example.test>', subject: 'Contract draft', text: 'Can you review the contract draft by Friday?' });
  boxMsg('t-replied', { from: 'Owner <owner@example.test>', to: 'sam@client.example.test', subject: 'Re: Contract draft', labels: ['SENT'], text: 'Reviewed, comments inline.' });
  boxMsg('t-quoted', { from: 'Ana Cruz <ana@vendor.example.test>', subject: 'Re: Documents', to: 'team@vendor.example.test, owner@example.test',
    text: 'Thanks, received the documents.\n\nOn Mon, Owner <owner@example.test> wrote:\n> Could you confirm you got them?' });
  boxMsg('t-own', { from: 'Kai Lim <kai@partner.example.test>', subject: 'Partnership call', text: 'Are you available for a call next week?' });
  const own = boxMsg('t-own', { from: 'Owner <owner@example.test>', to: 'kai@partner.example.test', subject: 'Re: Partnership call', labels: ['DRAFT'], text: 'Draft I started myself' });
  S.box.drafts.set('r-own', own.id);
}
function parseRaw(raw) {
  const text = Buffer.from(String(raw).replace(/-/g, '+').replace(/_/g, '/'), 'base64').toString('utf8');
  const [head, ...rest] = text.split('\r\n\r\n');
  const headers = head.split('\r\n').map(l => { const i = l.indexOf(':'); return { name: l.slice(0, i), value: l.slice(i + 1).trim() }; });
  const enc = (headers.find(h => /content-transfer-encoding/i.test(h.name)) || {}).value;
  const body = enc === 'base64' ? Buffer.from(rest.join('\r\n').replace(/\s+/g, ''), 'base64').toString('utf8') : rest.join('\r\n');
  return { headers, body };
}
function boxRoute(req, res, p, q, body) {
  const B = S.box; const base = '/gmail2/v1/users/me';
  if (/\/send$|\/trash$/.test(p) || req.method === 'DELETE') return json(res, 403, { error: 'this mock refuses send, trash and delete' });
  if (p === base + '/profile') return json(res, 200, { emailAddress: 'owner@example.test' });
  if (p === base + '/labels' && req.method === 'GET') return json(res, 200, { labels: [...B.labels.values()] });
  if (p === base + '/labels' && req.method === 'POST') { const l = { id: `Label_N${B.nextLabel++}`, name: body.name, type: 'user' }; B.labels.set(l.id, l); return json(res, 200, l); }
  if (p === base + '/messages' && req.method === 'GET') {
    const qq = String(q.q || '');
    const pick = /in:sent/.test(qq) ? m => m.labelIds.includes('SENT') : /label:mindora-reply-needed/.test(qq) ? m => m.labelIds.includes('Label_RN') : m => m.labelIds.includes('INBOX');
    const rows = [...B.messages.values()].filter(m => !m.labelIds.includes('DRAFT') && pick(m)).sort((a, b) => Number(b.internalDate) - Number(a.internalDate));
    return json(res, 200, { messages: rows.slice(0, Number(q.maxResults || 100)).map(m => ({ id: m.id, threadId: m.threadId })) });
  }
  let m = p.match(/^\/gmail2\/v1\/users\/me\/messages\/([^/]+)(\/modify)?$/);
  if (m) {
    const msg = B.messages.get(m[1]); if (!msg) return json(res, 404, { error: { code: 404, message: 'Requested entity was not found.' } });
    if (!m[2]) return json(res, 200, msg);
    const add = body.addLabelIds || []; const rem = body.removeLabelIds || [];
    if (rem.includes('INBOX')) return json(res, 400, { error: { message: 'this mock refuses to archive' } });
    msg.labelIds = [...new Set([...msg.labelIds.filter(x => !rem.includes(x)), ...add])]; return json(res, 200, { id: msg.id, threadId: msg.threadId, labelIds: msg.labelIds });
  }
  m = p.match(/^\/gmail2\/v1\/users\/me\/threads\/([^/]+)$/);
  if (m) { const ms = [...B.messages.values()].filter(x => x.threadId === m[1]); return ms.length ? json(res, 200, { id: m[1], messages: ms }) : json(res, 404, { error: { code: 404, message: 'not found' } }); }
  if (p === base + '/drafts' && req.method === 'POST') {
    const { headers, body: text } = parseRaw(body.message.raw); const tid = body.message.threadId;
    if (![...B.messages.values()].some(x => x.threadId === tid)) return json(res, 404, { error: { message: 'thread not found' } });
    const msg = boxMsg(tid, { from: 'Owner <owner@example.test>', to: (headers.find(h => h.name === 'To') || {}).value, subject: (headers.find(h => h.name === 'Subject') || {}).value, labels: ['DRAFT'],
      headers: Object.fromEntries(headers.filter(h => /^(x-mindora-draft|in-reply-to|references)$/i.test(h.name)).map(h => [h.name, h.value])), text });
    const id = `r-${B.nextDraft++}`; B.drafts.set(id, msg.id); B.created++;
    return json(res, 200, { id, message: { id: msg.id, threadId: tid, labelIds: msg.labelIds } });
  }
  m = p.match(/^\/gmail2\/v1\/users\/me\/drafts\/([^/]+)$/);
  if (m) { const mid = B.drafts.get(m[1]); const msg = mid && B.messages.get(mid); if (!msg) return json(res, 404, { error: { code: 404, message: 'not found' } });
    return json(res, 200, { id: m[1], message: { id: msg.id, threadId: msg.threadId, labelIds: msg.labelIds, payload: { headers: msg.payload.headers.filter(h => /x-mindora-draft|in-reply-to/i.test(h.name)) } } }); }
  return json(res, 404, { error: 'not found' });
}
function boxState() {
  const B = S.box; const dec = msg => Buffer.from(msg.payload.body.data.replace(/-/g, '+').replace(/_/g, '/'), 'base64').toString('utf8');
  return { created: B.created, mcpCalls: B.mcpCalls, labels: [...B.labels.values()],
    messages: [...B.messages.values()].map(x => ({ id: x.id, threadId: x.threadId, labelIds: x.labelIds, headers: Object.fromEntries(x.payload.headers.map(h => [h.name.toLowerCase(), h.value])), text: dec(x) })) };
}reset();

function listEvents(cal, q) {
  let rows = [...(S.cal[cal] || new Map()).values()];
  if (q.syncToken) {
    const s = Number(String(q.syncToken).replace('tok-', ''));
    if (!(s >= S.minValidSeq)) return [410, { error: { code: 410, message: 'Sync token is no longer valid, a full sync is required.' } }];
    rows = rows.filter(r => r.seq > s);
  } else {
    if (q.showDeleted !== 'true') rows = rows.filter(r => r.event.status !== 'cancelled');
    const t = x => Date.parse(x && (x.dateTime || x.date) || 0);
    if (q.timeMin) rows = rows.filter(r => t(r.event.end) > Date.parse(q.timeMin) || r.event.recurrence);
    if (q.timeMax) rows = rows.filter(r => t(r.event.start) < Date.parse(q.timeMax));
  }
  rows.sort((a, b) => a.seq - b.seq);
  const size = Math.min(Number(q.maxResults || 250), 3);
  const off = Number(q.pageToken ? String(q.pageToken).slice(2) : 0);
  const body = { kind: 'calendar#events', summary: cal, timeZone: 'Asia/Manila', items: rows.slice(off, off + size).map(r => r.event) };
  if (off + size < rows.length) body.nextPageToken = `p-${off + size}`; else body.nextSyncToken = `tok-${S.seq}`;
  return [200, body];
}

function mindoraRecord(r) {
  if (!r || !r.source || !r.externalId || !r.content) return [422, { error: 'source, externalId and content are required', outcome: 'rejected' }];
  const hash = crypto.createHash('sha256').update(String(r.content).trim()).digest('hex');
  const key = r.idempotencyKey || `${r.source}:${r.externalId}:${hash}`;
  const dup = S.records.find(x => x.idempotencyKey === key);
  if (dup) return [200, { outcome: 'duplicate', revision: dup.revision }];
  const prev = S.records.filter(x => x.source === r.source && x.externalId === r.externalId).sort((a, b) => b.revision - a.revision)[0];
  if (prev && prev.hash === hash) return [200, { outcome: 'unchanged', revision: prev.revision }];
  const rec = { source: r.source, externalId: r.externalId, revision: (prev ? prev.revision : 0) + 1, idempotencyKey: key, hash, title: r.title, content: r.content, metadata: r.metadata || {}, receivedAt: new Date().toISOString(), previous: prev ? prev.revision : null };
  S.records.push(rec);
  return [200, { outcome: prev ? 'revised' : 'created', revision: rec.revision }];
}

function json(res, status, body) { res.writeHead(status, { 'content-type': 'application/json' }); res.end(JSON.stringify(body)); }
function readBody(req) { return new Promise(r => { let s = ''; req.on('data', d => s += d); req.on('end', () => { try { r(s ? JSON.parse(s) : {}); } catch { r(null); } }); }); }

http.createServer(async (req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = u.pathname; const q = Object.fromEntries(u.searchParams);
  S.requests.push({ at: new Date().toISOString(), method: req.method, path: p.replace(/\/messages\/[^/]+/, '/messages/:id') });
  if (S.requests.length > 500) S.requests.shift();
  const body = ['POST', 'PUT', 'PATCH'].includes(req.method) ? await readBody(req) : null;

  // ---- test control
  if (p === '/__reset') { reset(); return json(res, 200, { ok: true }); }
  if (p === '/__state') return json(res, 200, {
    seq: S.seq, records: S.records.map(({ content, ...r }) => ({ ...r, contentPreview: String(content).slice(0, 120) })), actions: S.actions,
    messages: [...S.messages.values()], labels: [...S.labels.values()], modifyCalls: S.modifyCalls, simulated: S.simulated, chaos: S.chaos, requests: S.requests.slice(-30), box: boxState(),
  });
  if (p === '/__mutate' && req.method === 'POST') {
    const b = body || {}; const cal = b.calendarId || 'primary';
    if (b.op === 'create' || b.op === 'update') return json(res, 200, putEvent(cal, b.event));
    if (b.op === 'cancel') return json(res, 200, putEvent(cal, { id: b.id, status: 'cancelled' }));
    if (b.op === 'cancelOccurrence' || b.op === 'modifyOccurrence') {
      const id = `${b.masterId}_${String(b.originalStart).replace(/[-:.]/g, '')}`;
      return json(res, 200, putEvent(cal, { id, recurringEventId: b.masterId, originalStartTime: { dateTime: b.originalStart }, status: b.op === 'cancelOccurrence' ? 'cancelled' : 'confirmed',
        summary: b.summary || 'Moved occurrence', start: { dateTime: b.newStart || b.originalStart }, end: { dateTime: b.newEnd || b.originalStart } }));
    }
    if (b.op === 'expireTokens') { S.seq++; S.minValidSeq = S.seq; return json(res, 200, { minValidSeq: S.minValidSeq }); }
    if (b.op === 'failNext') { S.failNext.push({ prefix: b.prefix || '/calendar', status: b.status || 429, count: b.count || 1 }); return json(res, 200, { failNext: S.failNext }); }
    if (b.op === 'mailEditDraft' || b.op === 'mailDeleteDraft') {
      const msg = [...S.box.messages.values()].find(x => x.threadId === b.threadId && x.labelIds.includes('DRAFT') && x.payload.headers.some(h => /x-mindora-draft/i.test(h.name)));
      if (!msg) return json(res, 404, { error: 'no draft' });
      if (b.op === 'mailEditDraft') msg.payload.body.data = b64u(b.text); else { S.box.messages.delete(msg.id); for (const [k, v] of S.box.drafts) if (v === msg.id) S.box.drafts.delete(k); }
      return json(res, 200, { ok: true });
    }
    if (b.op === 'mailAddMessage') return json(res, 200, boxMsg(b.threadId, b.message));
    if (b.op === 'chaos') { S.chaos[b.name] = { failuresLeft: b.failures || 2, calls: 0 }; return json(res, 200, S.chaos[b.name]); }
    return json(res, 400, { error: 'unknown op' });
  }
  const f = S.failNext.find(x => p.startsWith(x.prefix));
  if (f) { if (--f.count <= 0) S.failNext.splice(S.failNext.indexOf(f), 1); return json(res, f.status, { error: { code: f.status, message: f.status === 429 ? 'Rate Limit Exceeded' : 'Service Unavailable' } }); }

  // ---- Google Calendar (read-only)
  let m = p.match(/^\/calendar\/v3\/calendars\/([^/]+)\/events$/);
  if (m) { if (req.method !== 'GET') return json(res, 405, { error: 'read-only' }); const [s, b] = listEvents(decodeURIComponent(m[1]), q); return json(res, s, b); }

  // ---- Gmail subset
  if (p === '/gmail/v1/users/me/labels' && req.method === 'GET') return json(res, 200, { labels: [...S.labels.values()] });
  if (p === '/gmail/v1/users/me/labels' && req.method === 'POST') {
    if (!body || !body.name) return json(res, 400, { error: { message: 'name required' } });
    if ([...S.labels.values()].some(l => l.name.toLowerCase() === body.name.toLowerCase())) return json(res, 409, { error: { code: 409, message: 'Label name exists or conflicts' } });
    const l = { id: `Label_${S.nextLabel++}`, name: body.name, type: 'user' }; S.labels.set(l.id, l); return json(res, 200, l);
  }
  m = p.match(/^\/gmail\/v1\/users\/me\/labels\/([^/]+)$/);
  if (m && req.method === 'GET') { const l = S.labels.get(m[1]); if (!l) return json(res, 404, { error: { message: 'not found' } }); const n = [...S.messages.values()].filter(x => x.labelIds.includes(l.id)).length; return json(res, 200, { ...l, messagesTotal: n, threadsTotal: n }); }
  m = p.match(/^\/gmail\/v1\/users\/me\/messages\/([^/]+)(\/modify)?$/);
  if (m) {
    const msg = S.messages.get(m[1]);
    if (!msg) return json(res, 404, { error: { code: 404, message: 'Requested entity was not found.' } });
    if (!m[2] && req.method === 'GET') return json(res, 200, msg);
    if (m[2] && req.method === 'POST') {
      S.modifyCalls++;
      const add = (body && body.addLabelIds) || []; const rem = (body && body.removeLabelIds) || [];
      for (const id of add) if (!S.labels.has(id)) return json(res, 400, { error: { message: `Invalid label: ${id}` } });
      msg.labelIds = [...new Set([...msg.labelIds.filter(x => !rem.includes(x)), ...add])];
      return json(res, 200, msg);
    }
  }
  if (/^\/gmail\/v1\/users\/me\/(messages\/[^/]+\/(send|trash)|messages\/send|drafts\/send)/.test(p) || req.method === 'DELETE') return json(res, 403, { error: 'this mock refuses send, trash and delete' });

  if (p.startsWith('/gmail2/')) return boxRoute(req, res, p, q, body);
  if (p === '/mindora-mcp/v1/mcp' && req.method === 'POST') {   // knowledge search: synthetic notes, no auth (loopback, like the real service)
    S.box.mcpCalls++;
    const results = [{ title: 'Interview notes: HR Example screening', path: 'evidence/hr-example-screening.md', text: 'Screening call with HR Example on the Solutions Architect role.' },
      { title: 'Unrelated newsletter', path: 'evidence/newsletter.md', text: 'Weekly digest.' }];
    return json(res, 200, { jsonrpc: '2.0', id: body && body.id, result: { content: [{ type: 'text', text: JSON.stringify({ query: body.params.arguments.query, results }) }] } });
  }

  // ---- Mindora-shaped intake (bearer token)
  if (p.startsWith('/mindora/')) {
    if (req.headers.authorization !== `Bearer ${TOKEN}`) return json(res, 401, { error: 'unauthorized' });
    if (p === '/mindora/v1/health') return json(res, 200, { status: 'ok' });
    if (p === '/mindora/v1/records' && req.method === 'POST') { const [s, b] = mindoraRecord(body); return json(res, s, b); }
    if (p === '/mindora/v1/email/actions' && req.method === 'GET') {
      const now = Date.now(); const lim = Math.min(Number(q.limit || 20), 100);
      const take = S.actions.filter(a => a.kind === (q.kind || 'label') && (a.status === 'pending' || (a.status === 'claimed' && a.claimedUntil < now))).slice(0, lim);
      take.forEach(a => { a.status = 'claimed'; a.attempts++; a.claimedUntil = now + 600000; });
      return json(res, 200, { actions: take.map(a => ({ id: a.id, kind: a.kind, payload: a.payload, attempts: a.attempts })) });
    }
    m = p.match(/^\/mindora\/v1\/email\/actions\/(\d+)\/result$/);
    if (m && req.method === 'POST') {
      const a = S.actions.find(x => x.id === Number(m[1])); if (!a) return json(res, 404, { error: 'no such action' });
      if (a.status === 'done') return json(res, 200, { outcome: 'already_done' });
      a.status = body.ok ? 'done' : (a.attempts >= 8 ? 'failed' : 'pending'); a.result = body.providerResult || null; a.error = body.error || null; a.claimedUntil = 0;
      return json(res, 200, { outcome: a.status });
    }
    return json(res, 404, { error: 'not found' });
  }

  // ---- chaos endpoint: fails N times, then answers 200
  m = p.match(/^\/chaos\/([\w-]+)$/);
  if (m) { const c = S.chaos[m[1]] ||= { failuresLeft: 0, calls: 0 }; c.calls++; if (c.failuresLeft > 0) { c.failuresLeft--; return json(res, 503, { error: 'temporarily unavailable', calls: c.calls }); } return json(res, 200, { ok: true, calls: c.calls }); }

  // ---- simulated business actions (recorded only)
  if (p === '/actions/simulate' && req.method === 'POST') { const a = { id: S.simulated.length + 1, at: new Date().toISOString(), ...body, executed: false, note: 'simulated: nothing was sent or changed' }; S.simulated.push(a); return json(res, 200, a); }

  json(res, 404, { error: 'not found' });
}).listen(port, '127.0.0.1', () => console.log(`mock stack on http://127.0.0.1:${port}`));
