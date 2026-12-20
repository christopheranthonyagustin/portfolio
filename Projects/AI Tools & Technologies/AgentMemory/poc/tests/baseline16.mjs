// Original 16 synthetic values, sent through the running server; checks the reply from /export and the files on disk.
import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { CACHE, POC } from './../scripts/env.mjs';
import { url, SECRET } from './../scripts/server.mjs';
const r = (s, n) => s.repeat(n);
const cases = [
 ['env assignment, long','API_KEY=abcdEFGH1234567890abcdEFGH12','abcdEFGH1234567890abcdEFGH12'],['env password, short','DB_PASSWORD=Winter2026!','Winter2026!'],
 ['password in prose','the password is Winter2026!','Winter2026!'],['connection string','Server=db;User Id=sa;Password=Sup3rS3cret!;','Sup3rS3cret!'],
 ['url credentials','postgres://bob:hunter2secret@localhost/db','hunter2secret'],['openai key','sk-proj-'+r('A1b2C3d4E5',4),r('A1b2C3d4E5',4)],
 ['github token','ghp_'+r('a1B2c3D4e5',4),r('a1B2c3D4e5',4)],['telegram bot token','123456789:AAH'+r('x1Y2z3W4v5',3)+'ab',r('x1Y2z3W4v5',3)],
 ['google client secret','GOCSPX-a1B2c3D4e5f6G7h8','a1B2c3D4e5f6G7h8'],['private key block','-----BEGIN PRIVATE KEY-----\nMIIabc\n-----END PRIVATE KEY-----','MIIabc'],
 ['json password','{"password":"Winter2026!"}','Winter2026!'],['private tag','<private>my note</private>','my note'],
 ['email address','jane.doe@example.com','jane.doe@example.com'],['phone','+63 917 555 0100','917 555 0100'],['credit card','4111 1111 1111 1111','4111 1111 1111 1111'],['person name','Jane Doe, born 1 Jan 1990','Jane Doe, born 1 Jan 1990']];
const call = async (p, body) => (await fetch(url('baseline') + p, { method: body ? 'POST' : 'GET', headers: { 'content-type': 'application/json', authorization: 'Bearer ' + SECRET }, body: body && JSON.stringify(body) }));
const noauth = (await fetch(url('baseline') + '/export')).status;
const out = [];
for (const [i, [name, text, needle]] of cases.entries()) { const x = await call('/remember', { content: `case${i} ${text}`, project: `bench-${i}` }); const j = await x.json(); out.push({ name, status: x.status, needle, stored: j.memory?.content }); }
await new Promise(r => setTimeout(r, 8000));
const exp = JSON.parse(await (await call('/export')).text());
const files = readdirSync(join(CACHE, 'data-baseline'), { recursive: true, withFileTypes: true }).filter(f => f.isFile() && !/packages/.test(f.parentPath)).map(f => { try { return [f.name, readFileSync(join(f.parentPath, f.name)).toString('latin1')]; } catch { return [f.name, '']; } });
const mem = exp.memories ?? [];
for (const [i, o] of out.entries()) { const c = o.stored ?? mem.find(m => m.content.startsWith(`case${i} `))?.content; o.stored = c; o.redacted = c === undefined ? 'unknown' : !c.includes(o.needle);
  o.onDisk = files.filter(([, t]) => t.includes(`case${i} `) && t.split(`case${i} `).slice(1).some(s => s.slice(0, 120).includes(o.needle))).map(f => f[0]); delete o.needle; }
writeFileSync(join(POC, 'results', 'baseline-16-live.json'), JSON.stringify({ version: '0.9.38', noAuthStatus: noauth, results: out }, null, 1));
console.log('no key ->', noauth); for (const o of out) console.log(o.redacted === true ? 'REDACTED' : o.redacted === false ? 'KEPT    ' : 'UNKNOWN ', o.status, o.name, '| disk:', o.onDisk.join(',') || '-');
