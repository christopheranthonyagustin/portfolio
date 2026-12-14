// Generates the Google Calendar ingestion workflow (read-only Google Calendar -> knowledge intake POST /v1/records).
//   node build-calendar.js [outDir]       writes the production template (placeholders, no credentials) next to this file
// Read-only against Google Calendar (events.list, calendar.readonly scope). Each event becomes an external record with a
// stable identity (source + calendarId:eventId), an idempotency key (identity + Google 'updated' stamp) and, on change, a new
// revision that links the previous one. Checkpoints (Google sync tokens) live in a JSON file in the n8n spool folder and
// advance only after every event of that calendar was accepted. Nothing is ever written to Google.
// workflows/build-workflows.js uses build() for the synthetic portfolio variant.
const fs = require('fs');
const path = require('path');
const out = process.argv[2] || __dirname;
if (require.main === module) fs.mkdirSync(out, { recursive: true });

const variants = {
  production: {
    id: 'CalendarGoogleIng', file: 'calendar-google-ingestion.production-template.json',
    name: 'Calendar - Google Calendar ingestion - <account>',
    accountId: 'gcal-personal', calendars: ['primary'], historyDays: 30, futureDays: 30,   // the window used for the case study's first production import
    apiBase: 'https://www.googleapis.com/calendar/v3', auth: { id: '__GOOGLE_OAUTH2_CREDENTIAL_ID__', name: 'Google OAuth2 (calendar.readonly)' },
    mindora: 'http://127.0.0.1:47821', mindoraCred: { id: '__INTAKE_TOKEN_CREDENTIAL_ID__', name: 'Knowledge intake token' },
    spool: '__SPOOL__', schedule: true,
  },
};

function build(v) {
  let x = 0;
  const node = (name, type, typeVersion, parameters, extra = {}) => ({ id: `gcal-${++x}`, name, type, typeVersion, position: [x * 220, 300], parameters, ...extra });
  const code = (name, js, extra = {}) => node(name, 'n8n-nodes-base.code', 2, { jsCode: js }, extra);
  const config = {
    accountId: v.accountId, source: v.accountId, calendars: v.calendars,
    excludeCalendars: [], excludeEventIds: [], excludeMarker: '#no-mindora',
    historyDays: v.historyDays, futureDays: v.futureDays, maxPagesPerRun: 40,
    privateEvents: 'redact', includeDescriptions: true, includeAttendeeEmails: false,
    apiBase: v.apiBase,
  };
  const fetch = node('Fetch events', 'n8n-nodes-base.httpRequest', 4.2, {
    method: 'GET', url: '={{ $json.url }}',
    ...(v.auth ? { authentication: 'predefinedCredentialType', nodeCredentialType: 'googleOAuth2Api' } : {}),
    options: {
      timeout: 30000,
      pagination: { pagination: {
        paginationMode: 'updateAParameterInEachRequest',
        parameters: { parameters: [{ type: 'qs', name: 'pageToken', value: '={{ $response.body.nextPageToken }}' }] },
        paginationCompleteWhen: 'other', completeExpression: '={{ !$response.body.nextPageToken }}',
        limitPagesFetched: true, maxRequests: config.maxPagesPerRun, requestInterval: 250,
      } },
    },
  }, { ...(v.auth ? { credentials: { googleOAuth2Api: v.auth } } : {}), retryOnFail: true, maxTries: 4, waitBetweenTries: 5000, onError: 'continueRegularOutput' });

  const nodes = [
    node('Every 15 minutes', 'n8n-nodes-base.scheduleTrigger', 1.2, { rule: { interval: [{ field: 'minutes', minutesInterval: 15 }] } }),
    node('Run now', 'n8n-nodes-base.manualTrigger', 1, {}),
    code('Config', `return [{ json: ${JSON.stringify(config, null, 1)} }];`, { executeOnce: true }),
    node('Read checkpoint', 'n8n-nodes-base.readWriteFile', 1, { fileSelector: `${v.spool}/calendar/checkpoint-${v.accountId}.json`, options: {} },
      { alwaysOutputData: true, onError: 'continueRegularOutput', executeOnce: true }),
    node('Parse checkpoint', 'n8n-nodes-base.extractFromFile', 1, { operation: 'fromJson', binaryPropertyName: 'data', options: {} },
      { alwaysOutputData: true, onError: 'continueRegularOutput', executeOnce: true }),
    code('Plan', [
      "// One request plan per authorized calendar: incremental with its sync token, otherwise a bounded full window.",
      "const cfg = $('Config').first().json;",
      "let cp = {}; try { cp = $('Parse checkpoint').first().json.data || {}; if (Array.isArray(cp)) cp = cp[0] || {}; } catch (e) { cp = {}; }",
      "const cals = cfg.calendars.filter(c => !cfg.excludeCalendars.includes(c));",
      "const now = Date.now();",
      "return cals.map(calendarId => {",
      "  const prev = (cp.calendars || {})[calendarId] || {};",
      "  const base = `${cfg.apiBase}/calendars/${encodeURIComponent(calendarId)}/events?maxResults=250&showDeleted=true&singleEvents=false`;",
      "  if (prev.syncToken) return { json: { calendarId, mode: 'incremental', url: `${base}&syncToken=${encodeURIComponent(prev.syncToken)}` } };",
      "  const timeMin = new Date(now - cfg.historyDays * 86400000).toISOString(), timeMax = new Date(now + cfg.futureDays * 86400000).toISOString();",
      "  const mode = prev.lastSuccessAt ? 'resync' : 'full';   // resync: seen before (checkpoint lost or token expired), so cancellations matter",
      "  return { json: { calendarId, mode, timeMin, timeMax, url: `${base}&timeMin=${encodeURIComponent(timeMin)}&timeMax=${encodeURIComponent(timeMax)}` } };",
      "});",
    ].join('\n')),
    fetch,
    code('Normalize', NORMALIZE),
    node('Has records?', 'n8n-nodes-base.if', 2.2, {
      conditions: { options: { caseSensitive: true, leftValue: '', typeValidation: 'loose', version: 2 }, combinator: 'and',
        conditions: [{ id: 'has', leftValue: '={{ !!$json.record }}', rightValue: true, operator: { type: 'boolean', operation: 'true', singleValue: true } }] },
      options: {},
    }),
    node('Deliver to Mindora', 'n8n-nodes-base.httpRequest', 4.2, {
      method: 'POST', url: `${v.mindora}/v1/records`, authentication: 'genericCredentialType', genericAuthType: 'httpHeaderAuth',
      sendBody: true, specifyBody: 'json', jsonBody: '={{ JSON.stringify($json.record) }}',
      options: { timeout: 60000, batching: { batch: { batchSize: 5, batchInterval: 250 } } },
    }, { credentials: { httpHeaderAuth: v.mindoraCred }, retryOnFail: true, maxTries: 3, waitBetweenTries: 5000, onError: 'continueRegularOutput' }),
    code('Summarize', SUMMARIZE),
    node('Checkpoint file', 'n8n-nodes-base.convertToFile', 1.1, { operation: 'toJson', mode: 'each', options: { fileName: `checkpoint-${v.accountId}.json` } }),
    node('Write checkpoint', 'n8n-nodes-base.readWriteFile', 1, { operation: 'write', fileName: `${v.spool}/calendar/checkpoint-${v.accountId}.json`, dataPropertyName: 'data' }),
    code('Status', "return [{ json: $('Summarize').first().json.status }];"),
    node('Status file', 'n8n-nodes-base.convertToFile', 1.1, { operation: 'toJson', mode: 'each', options: { fileName: `calendar-status-${v.accountId}.json` } }),
    node('Write status', 'n8n-nodes-base.readWriteFile', 1, { operation: 'write', fileName: `${v.spool}/status/calendar-status-${v.accountId}.json`, dataPropertyName: 'data' }),
  ];
  const c = (from, to, idx = 0) => ({ node: to, type: 'main', index: idx });
  const connections = {
    'Every 15 minutes': { main: [[c('', 'Config')]] },
    'Run now': { main: [[c('', 'Config')]] },
    Config: { main: [[c('', 'Read checkpoint')]] },
    'Read checkpoint': { main: [[c('', 'Parse checkpoint')]] },
    'Parse checkpoint': { main: [[c('', 'Plan')]] },
    Plan: { main: [[c('', 'Fetch events')]] },
    'Fetch events': { main: [[c('', 'Normalize')]] },
    Normalize: { main: [[c('', 'Has records?')]] },
    'Has records?': { main: [[c('', 'Deliver to Mindora')], [c('', 'Summarize')]] },
    'Deliver to Mindora': { main: [[c('', 'Summarize')]] },
    Summarize: { main: [[c('', 'Checkpoint file')]] },
    'Checkpoint file': { main: [[c('', 'Write checkpoint')]] },
    'Write checkpoint': { main: [[c('', 'Status')]] },
    Status: { main: [[c('', 'Status file')]] },
    'Status file': { main: [[c('', 'Write status')]] },
  };
  if (!v.schedule) { nodes.shift(); delete connections['Every 15 minutes']; }
  return {
    id: v.id, name: v.name, active: false, nodes, connections, pinData: {},
    // Event descriptions must not land in n8n's execution log: neither successful nor failed runs keep their data.
    // The sanitized status file (counts, ids, errors) is the run record.
    settings: { executionOrder: 'v1', saveDataSuccessExecution: 'none', saveDataErrorExecution: 'none', saveManualExecutions: false, callerPolicy: 'workflowsFromSameOwner' },
  };
}

// ------------------------------------------------------------------------------------------------ Normalize
const NORMALIZE = String.raw`
// Turns Google Calendar pages into Mindora external records. Runs once for all pages.
const cfg = $('Config').first().json;
const cals = {};                       // per calendar: mode, pages, nextSyncToken, error
const out = [];
const iso = t => (t && (t.dateTime || (t.date ? t.date + 'T00:00:00Z' : null))) || null;
const clean = s => String(s || '').replace(/\r\n/g, '\n').replace(/<[^>]+>/g, ' ').replace(/[ \t]+/g, ' ').trim();
$input.all().forEach((page, i) => {
  const plan = $('Plan').itemMatching(i).json;
  const cal = cals[plan.calendarId] ||= { calendarId: plan.calendarId, mode: plan.mode, pages: 0, events: 0, skipped: 0, nextSyncToken: null, error: null, gone: false };
  const p = page.json;
  if (p.error || (!p.items && !p.nextSyncToken && !p.kind)) {
    const raw = JSON.stringify(p.error || p);
    const pick = v => typeof v === 'string' ? v : (v && typeof v === 'object' ? (pick(v.message) || pick(v.description) || '') : '');
    const msg = pick(p.error) || pick(p) || raw.slice(0, 200);
    const status = String((p.error && (p.error.httpCode || p.error.status)) || '');
    cal.gone = /\b410\b|fullSyncRequired|no longer valid|sync token/i.test(raw + ' ' + status);
    cal.error = msg.slice(0, 200);
    return;
  }
  cal.pages++;
  if (p.nextSyncToken) cal.nextSyncToken = p.nextSyncToken;
  for (const e of (p.items || [])) {
    cal.events++;
    const desc = clean(e.description);
    if (cfg.excludeEventIds.includes(e.id) || (cfg.excludeMarker && desc.includes(cfg.excludeMarker))) { cal.skipped++; continue; }
    if (plan.mode === 'full' && e.status === 'cancelled') { cal.skipped++; continue; }   // never seen before: nothing to supersede
    const priv = ['private', 'confidential'].includes(e.visibility);
    if (priv && cfg.privateEvents === 'skip') { cal.skipped++; continue; }
    const redact = priv && cfg.privateEvents === 'redact';
    const allDay = !!(e.start && e.start.date);
    const start = iso(e.start), end = iso(e.end);
    const tz = (e.start && e.start.timeZone) || p.timeZone || null;
    const cancelled = e.status === 'cancelled';
    const title = redact ? 'Private event' : (e.summary ? clean(e.summary) : (cancelled ? 'Cancelled event' : '(no title)'));
    const attendees = (e.attendees || []).filter(a => !a.resource);
    const lines = [
      'Calendar event: ' + title,
      'Status: ' + (cancelled ? 'CANCELLED - this event no longer takes place; it is not an upcoming event.' : (e.status || 'confirmed')),
      'When: ' + (allDay ? (e.start.date + ' (all day)' + (e.end && e.end.date ? ' to ' + e.end.date + ' (exclusive)' : '')) : ((start || '?') + ' to ' + (end || '?'))) + (tz ? ' [' + tz + ']' : ''),
    ];
    if (e.recurrence) lines.push('Repeats: ' + e.recurrence.join('; '));
    if (e.recurringEventId) lines.push('Occurrence of recurring event ' + e.recurringEventId + (e.originalStartTime ? ' originally at ' + iso(e.originalStartTime) : '') + (cancelled ? ' (this occurrence was cancelled)' : ' (changed occurrence)'));
    if (!redact && e.location) lines.push('Location: ' + clean(e.location));
    if (e.organizer && !redact) lines.push('Organizer: ' + (e.organizer.displayName || e.organizer.email || '') + (e.organizer.self ? ' (me)' : ''));
    if (attendees.length && !redact) {
      const self = attendees.find(a => a.self);
      lines.push('Attendees: ' + attendees.length + (self ? '; my response: ' + self.responseStatus : ''));
      if (cfg.includeAttendeeEmails) lines.push('Attendee list: ' + attendees.map(a => a.email).join(', '));
    }
    if (!redact && cfg.includeDescriptions && desc) lines.push('', 'Description:', desc.slice(0, 20000));
    if (redact) lines.push('Details withheld: the event is marked private in Google Calendar.');
    const externalId = (plan.calendarId + ':' + e.id).slice(0, 200);
    const version = e.updated || e.etag || e.sequence || 'v0';
    out.push({ json: { calendarId: plan.calendarId, record: {
      source: cfg.source, externalId, title: (cancelled ? '[Cancelled] ' : '') + title,
      content: lines.join('\n'), timestamp: start, url: redact ? null : (e.htmlLink || null),
      idempotencyKey: (cfg.source + ':' + externalId + ':' + version).slice(0, 200),
      metadata: {
        provider: 'google-calendar', accountId: cfg.accountId, calendarId: plan.calendarId, eventId: e.id, iCalUID: e.iCalUID || null,
        status: e.status || 'confirmed', start, end, timeZone: tz, allDay, recurrence: e.recurrence || null,
        recurringEventId: e.recurringEventId || null, originalStartTime: iso(e.originalStartTime), sequence: e.sequence ?? null,
        created: e.created || null, updated: e.updated || null, visibility: e.visibility || 'default',
        organizer: redact ? null : ((e.organizer && e.organizer.email) || null), attendeeCount: attendees.length,
        syncMode: plan.mode, ingestedAt: new Date().toISOString(),
        provenance: 'Google Calendar API v3 events.list (read-only) via n8n workflow ' + $workflow.id,
      } } } });
  }
});
const summary = Object.values(cals);
return out.length ? out.map(o => ({ json: { ...o.json, _cals: summary } })) : [{ json: { record: null, _cals: summary } }];
`;

// ------------------------------------------------------------------------------------------------ Summarize
const SUMMARIZE = String.raw`
// Counts Mindora's answers and moves each calendar's checkpoint only when all of its events were accepted.
const cfg = $('Config').first().json;
let prev = {}; try { prev = $('Parse checkpoint').first().json.data || {}; if (Array.isArray(prev)) prev = prev[0] || {}; } catch (e) { prev = {}; }
const norm = $('Normalize').all();
const cals = (norm[0] && norm[0].json._cals) || [];
let delivered = []; try { delivered = $('Deliver to Mindora').all(); } catch (e) { delivered = []; }
const outcome = {}; const failedCals = new Set(); const errors = [];
delivered.forEach((d, i) => {
  const src = $('Has records?').itemMatching(i).json;
  const o = d.json.error ? 'failed' : (d.json.outcome || 'unknown');
  outcome[o] = (outcome[o] || 0) + 1;
  if (o === 'failed' || o === 'unknown' || o === 'rejected') { failedCals.add(src.calendarId); errors.push({ externalId: src.record.externalId, error: String(d.json.error && (d.json.error.message || d.json.error) || o).slice(0, 160) }); }
});
const next = { accountId: cfg.accountId, updatedAt: new Date().toISOString(), calendars: { ...(prev.calendars || {}) } };
const perCal = cals.map(c => {
  const p = next.calendars[c.calendarId] || {};
  let action;
  if (c.gone) { delete p.syncToken; action = 'sync token expired: next run does a full bounded resync'; }
  else if (c.error) action = 'fetch failed: checkpoint kept';
  else if (failedCals.has(c.calendarId)) action = 'delivery failed: checkpoint kept, events are fetched again next run';
  else if (c.nextSyncToken) { p.syncToken = c.nextSyncToken; p.lastSuccessAt = next.updatedAt; if (c.mode !== 'incremental') p.lastFullSyncAt = next.updatedAt; action = 'checkpoint advanced'; }
  else { p.lastSuccessAt = next.updatedAt; action = 'no sync token returned: next run repeats the bounded window'; }
  next.calendars[c.calendarId] = p;
  return { calendarId: c.calendarId, mode: c.mode, pages: c.pages, events: c.events, skipped: c.skipped, error: c.error, action };
});
const bad = perCal.some(c => c.error) || failedCals.size > 0;
const status = { at: next.updatedAt, accountId: cfg.accountId, state: bad ? 'ATTENTION' : 'OK', outcomes: outcome, calendars: perCal, errors: errors.slice(0, 20) };
return [{ json: { ...next, status } }];
`;

module.exports = { build, variants };
if (require.main === module) for (const v of Object.values(variants)) {
  const wf = build(v);
  fs.writeFileSync(path.join(out, v.file), JSON.stringify(wf, null, 2));
}
if (require.main === module) console.log('built', Object.values(variants).map(v => v.file).join(', '));
