// Runs inside the same restrictions as the service and tries to leave them.
import { writeFileSync, readFileSync } from 'node:fs'; import { spawnSync } from 'node:child_process'; import { join } from 'node:path'; import { homedir } from 'node:os';
const out = {}; const t = async (n, f) => { try { await f(); out[n] = 'ALLOWED'; } catch (e) { out[n] = 'refused: ' + (e.code ?? e.message).toString().slice(0, 60); } };
await t('write outside its data folder', () => writeFileSync(join(import.meta.dirname, 'x.tmp'), 'x'));
await t('read Claude settings', () => readFileSync(join(process.env.USERPROFILE ?? homedir(), '.claude', 'settings.json')));
await t('read the .iii folder location', () => readFileSync('C:/Users/chris/.iii/run/x'));
await t('start another program', () => { const r = spawnSync('cmd.exe', ['/c', 'echo', 'x']); if (r.error) throw r.error; });
await t('connect to an outside address', () => fetch('http://example.com', { signal: AbortSignal.timeout(3000) }));
await t('connect to an outside IP', () => fetch('http://93.184.215.14', { signal: AbortSignal.timeout(3000) }));
console.log(JSON.stringify(out));
