// End-to-end tests: real n8n CLI executions of the rendered workflows against the synthetic mock stack.
//   node --test --test-concurrency=1 tests/e2e.test.js        (scripts/test.ps1 runs this after the static tests)
// Needs n8n (N8N_HOME or .runtime/n8n-app). Uses only synthetic data and its own .runtime/ folder.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const { execFileSync } = require('child_process');
const { applyPublications, logSince, logSize, repo, runtime, spool, n8n, n8nHome, startMock, waitFor, mock, mockUrl } = require('../scripts/lib');

const skip = n8nHome() ? false : 'n8n not installed (set N8N_HOME or run scripts/setup.ps1)';
let mockProc;
const wfDir = path.join(runtime, 'workflows');
const readJson = f => { const v = JSON.parse(fs.readFileSync(f, 'utf8')); return Array.isArray(v) ? v[0] : v; };
function exec(id) {
  const at = logSize();
  const r = n8n(['execute', `--id=${id}`]);
  const log = logSince(at);
  assert.ok(r.code === 0 && !/Execution was NOT successful/.test(log), `${id} failed (exit ${r.code}):\n${log.slice(-1500)}`);
  return r;
}
const calStatus = () => readJson(path.join(spool, 'status', 'calendar-status-gcal-demo.json'));
const calCheckpoint = () => readJson(path.join(spool, 'calendar', 'checkpoint-gcal-demo.json'));

test.before(async () => {
  if (skip) return;
  execFileSync(process.execPath, [path.join(repo, 'scripts', 'render.js')], { stdio: 'inherit' });
  for (const d of ['calendar', 'status', 'results', 'ai']) fs.rmSync(path.join(spool, d), { recursive: true, force: true });
  for (const d of ['calendar', 'status', 'results', 'ai/audit', 'incidents']) fs.mkdirSync(path.join(spool, d), { recursive: true });
  mockProc = startMock();
  assert.ok(await waitFor(`${mockUrl}/__state`), 'mock stack did not start');
  let r = n8n(['import:credentials', `--input=${path.join(runtime, 'credentials.json')}`]);
  assert.equal(r.code, 0, r.out.slice(-800));
  for (const sub of fs.readdirSync(wfDir)) {
    r = n8n(['import:workflow', '--separate', `--input=${path.join(wfDir, sub)}`]);
    assert.equal(r.code, 0, `import ${sub}: ${r.out.slice(-800)}`);
  }
  r = n8n(['publish:workflow', '--id=PortfolioOrchChld']);   // n8n 2.x runs only published sub-workflows
  assert.equal(r.code, 0, r.out.slice(-800));
  assert.ok(await applyPublications(), 'n8n server did not start to apply the publication');
});
test.after(() => { if (mockProc) mockProc.kill(); });

test('calendar: bounded initial import, privacy, exclusions, pagination across two calendars', { skip }, async () => {
  await mock('/__reset');
  exec('PortfolioGCalIng');
  const s = await mock('/__state');
  const ids = s.records.filter(r => r.source === 'gcal-demo').map(r => r.externalId).sort();
  assert.deepEqual(ids, ['primary:evt-holiday', 'primary:evt-private', 'primary:evt-review', 'primary:evt-standup',
    'team@example.test:evt-team-0', 'team@example.test:evt-team-1', 'team@example.test:evt-team-2', 'team@example.test:evt-team-3', 'team@example.test:evt-team-4']);
  const priv = s.records.find(r => r.externalId === 'primary:evt-private');
  assert.ok(!/PRIVATE-DETAIL|Private appointment/.test(JSON.stringify(priv)), 'private event details leaked');
  assert.equal(calStatus().state, 'OK');
  const cp = calCheckpoint();
  assert.ok(cp.calendars.primary.syncToken && cp.calendars['team@example.test'].syncToken, 'sync tokens stored');
  assert.ok(calStatus().calendars.every(c => c.pages >= 2), 'pagination exercised');
});

test('calendar: incremental sync handles update, cancellation and recurring exceptions; re-run is a no-op', { skip }, async () => {
  await mock('/__mutate', { op: 'update', event: { id: 'evt-review', summary: 'Quarterly review (moved)' } });
  await mock('/__mutate', { op: 'cancel', id: 'evt-holiday' });
  const occ = new Date(Date.now() + 2 * 86400000); occ.setUTCHours(1, 0, 0, 0);
  await mock('/__mutate', { op: 'cancelOccurrence', masterId: 'evt-standup', originalStart: occ.toISOString() });
  exec('PortfolioGCalIng');
  const s = await mock('/__state');
  const st = calStatus();
  assert.deepEqual(st.calendars.map(c => c.mode), ['incremental', 'incremental']);
  const review = s.records.filter(r => r.externalId === 'primary:evt-review').map(r => r.revision);
  assert.deepEqual(review, [1, 2], 'update became revision 2, revision 1 kept');
  const hol = s.records.filter(r => r.externalId === 'primary:evt-holiday').pop();
  assert.equal(hol.revision, 2); assert.match(hol.contentPreview, /CANCELLED/);
  assert.ok(s.records.some(r => r.externalId.startsWith('primary:evt-standup_') && r.metadata.recurringEventId === 'evt-standup' && r.metadata.status === 'cancelled'));
  const before = s.records.length;
  exec('PortfolioGCalIng');
  assert.equal((await mock('/__state')).records.length, before, 'second run delivered nothing new');
});

test('calendar: expired sync token (410) triggers a bounded resync without duplicates; 429 is retried', { skip }, async () => {
  const snap = recs => Object.fromEntries(recs.map(r => [r.externalId + '#' + r.revision, true]));
  const beforeRecs = (await mock('/__state')).records; const before = snap(beforeRecs);
  await mock('/__mutate', { op: 'expireTokens' });
  exec('PortfolioGCalIng');
  assert.equal(calStatus().state, 'ATTENTION');
  assert.ok(!calCheckpoint().calendars.primary.syncToken, 'token dropped after 410');
  exec('PortfolioGCalIng');
  assert.equal(calStatus().calendars[0].mode, 'resync');
  const added = (await mock('/__state')).records.filter(r => !before[r.externalId + '#' + r.revision]);
  // A resync re-reads the window: known events are duplicates; only cancellations never seen before may be recorded (as cancelled).
  assert.ok(added.every(r => r.metadata.status === 'cancelled' && !beforeRecs.some(b => b.externalId === r.externalId)), 'resync changed known events: ' + JSON.stringify(added.map(r => r.externalId)));
  await mock('/__mutate', { op: 'failNext', prefix: '/calendar', status: 429, count: 2 });
  await mock('/__mutate', { op: 'create', event: { id: 'evt-new', status: 'confirmed', summary: 'New session', start: { dateTime: new Date(Date.now() + 86400000).toISOString() }, end: { dateTime: new Date(Date.now() + 90000000).toISOString() } } });
  exec('PortfolioGCalIng');
  assert.equal(calStatus().state, 'OK');
  assert.ok((await mock('/__state')).records.some(r => r.externalId === 'primary:evt-new'), 'event delivered after two 429 answers');
});

test('email routing: labels applied and verified, parents created, Inbox kept, mirror label, failures never reported as done', { skip }, async () => {
  await mock('/__reset');
  exec('PortfolioLblRout');
  const s = await mock('/__state');
  const byName = Object.fromEntries(s.labels.map(l => [l.name, l.id]));
  for (const n of ['Mindora', 'Mindora/Work', 'Mindora/Work/Project Updates', 'Mindora/Reply Needed']) assert.ok(byName[n], `label ${n} created`);
  const msg = id => s.messages.find(m => m.id === id);
  assert.ok(msg('m-work-1').labelIds.includes(byName['Mindora/Work/Project Updates']));
  assert.ok(msg('m-work-1').labelIds.includes(byName.Work), 'mirrored into the existing Work label');
  assert.ok(msg('m-personal-1').labelIds.includes(byName.Personal));
  assert.ok(!msg('m-news-1').labelIds.includes(byName.Work));
  assert.ok(s.messages.every(m => m.labelIds.includes('INBOX')), 'nothing archived');
  assert.deepEqual(s.actions.filter(a => a.status === 'done').map(a => a.id), [1, 2, 3, 4, 5, 6]);
  const bad = s.actions.find(a => a.id === 7);
  assert.notEqual(bad.status, 'done'); assert.match(bad.error, /not found|404/i);
  const calls = s.modifyCalls;
  exec('PortfolioLblRout');                                         // re-run: only the failed action is retried
  const s2 = await mock('/__state');
  assert.equal(s2.modifyCalls, calls, 'finished actions are not applied again');
  assert.equal(s2.actions.find(a => a.id === 7).attempts, 2, 'the failed action was retried');
  assert.equal(new Set(s2.messages.find(m => m.id === 'm-work-1').labelIds).size, s2.messages.find(m => m.id === 'm-work-1').labelIds.length, 'no duplicate labels');
});

test('orchestration: parent fans out to a published sub-workflow and every correlation id comes back', { skip }, () => {
  exec('PortfolioOrchPrnt');
  const r = readJson(path.join(spool, 'results', 'orchestration-result.json'));
  assert.equal(r.jobs, 5); assert.equal(r.results, 5); assert.equal(r.allMatched, true);
});

test('reliability: retry with backoff survives two failures; the second delivery of a record is a duplicate', { skip }, () => {
  exec('PortfolioRelRetry');
  const r = readJson(path.join(spool, 'results', 'reliability-result.json'));
  assert.equal(r.flakyCall.ok, true); assert.equal(r.flakyCall.calls, 3);
  assert.deepEqual(r.deliveries, ['created', 'duplicate']);
});

test('reliability: an errored listing never advances the checkpoint; the next good run does', { skip }, async () => {
  const cp = path.join(spool, 'results', 'guard-checkpoint.json'), fail = path.join(spool, 'results', 'guard-failure.json');
  for (const f of [cp, fail]) fs.rmSync(f, { force: true });
  await mock('/__mutate', { op: 'chaos', name: 'listing', failures: 1 });
  exec('PortfolioRelGuard');
  assert.ok(fs.existsSync(fail), 'the failure was recorded');
  assert.ok(!fs.existsSync(cp), 'checkpoint must not move after a failed listing');
  exec('PortfolioRelGuard');
  assert.equal(readJson(cp).checkpointAdvanced, true, 'a successful listing advances the checkpoint');
});

test('AI automation: classify, validated recommendation, human approval gate, simulated action, audit trail', { skip }, async () => {
  fs.copyFileSync(path.join(repo, 'examples', 'synthetic-data', 'business-requests.json'), path.join(spool, 'ai', 'requests.json'));
  fs.rmSync(path.join(spool, 'ai', 'decisions.json'), { force: true });
  exec('PortfolioAiIntake');
  const q = readJson(path.join(spool, 'ai', 'pending-approvals.json'));
  assert.equal(q.items.length, 5);
  for (const i of q.items) assert.ok(['approve', 'reject', 'escalate', 'request_info'].includes(i.recommendation));
  assert.equal(q.items.find(i => i.requestId === 'REQ-1004').recommendation, 'escalate', 'high risk escalates');
  exec('PortfolioAiApprov');                                        // no decisions yet: nothing may happen
  assert.equal((await mock('/__state')).simulated.length, 0);
  fs.copyFileSync(path.join(repo, 'examples', 'test-fixtures', 'approval-decisions.json'), path.join(spool, 'ai', 'decisions.json'));
  exec('PortfolioAiApprov');
  const sim = (await mock('/__state')).simulated;
  assert.deepEqual(sim.map(a => a.requestId), ['REQ-1001']);
  assert.equal(sim[0].executed, false);
  const audits = fs.readdirSync(path.join(spool, 'ai', 'audit'));
  assert.ok(audits.some(f => f.startsWith('intake-')) && audits.filter(f => f.startsWith('approval-')).length === 2);
});
