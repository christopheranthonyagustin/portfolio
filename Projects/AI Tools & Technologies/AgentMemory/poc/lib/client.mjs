import { readdirSync, readFileSync } from 'node:fs'; import { join, relative } from 'node:path';
import { url, SECRET, dataDir } from '../scripts/server.mjs'; import { CACHE } from '../scripts/env.mjs';
export const client = v => async (method, path, body) => { const r = await fetch(url(v) + path, { method, headers: { 'content-type': 'application/json', authorization: 'Bearer ' + SECRET }, body: body && JSON.stringify(body) }); const t = await r.text(); let j; try { j = JSON.parse(t); } catch { j = t; } return { status: r.status, body: j, text: t }; };
export const sleep = ms => new Promise(r => setTimeout(r, ms));
// Every file AgentMemory wrote: database, logs, home folder and server log (programs left out).
export function filesOf(v) { const roots = [dataDir(v), join(CACHE, `home-${v}`), join(CACHE, `run-${v}`)]; const out = [];
  for (const root of roots) for (const f of readdirSync(root, { recursive: true, withFileTypes: true })) { if (!f.isFile() || /packages|[\\/]bin$/.test(f.parentPath) || f.name.endsWith('.exe')) continue; try { out.push([relative(CACHE, join(f.parentPath, f.name)), readFileSync(join(f.parentPath, f.name))]); } catch {} }
  return out; }
export const where = (files, needle) => files.filter(([, b]) => b.includes(needle)).map(([n]) => decodeURIComponent(n.split(/[\\/]/).pop()));
let s = 777; export const tok = (n = 36) => Array.from({ length: n }, () => 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'[(s = (s * 1103515245 + 12345) % 2147483648) % 62]).join('');
export const gh = () => 'gh' + 'p_' + tok(36); // format the baseline does recognise
