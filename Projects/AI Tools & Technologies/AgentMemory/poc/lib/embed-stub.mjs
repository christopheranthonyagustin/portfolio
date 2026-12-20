// Local stand-in for an embedding service: records the text it is sent, returns word-hash vectors. Nothing leaves the computer.
import { createServer } from 'node:http';
export function embedStub(port, log) { const srv = createServer((q, r) => { let b = ''; q.on('data', d => b += d); q.on('end', () => { let j = {}; try { j = JSON.parse(b); } catch {} const inp = [].concat(j.input ?? []); log.push(...inp.map(String));
  const data = inp.map((t, index) => { const v = new Array(256).fill(0); for (const w of String(t).toLowerCase().match(/[a-z0-9]+/g) ?? []) { let h = 7; for (const c of w) h = (h * 31 + c.charCodeAt(0)) >>> 0; v[h % 256] += 1; } const n = Math.hypot(...v) || 1; return { object: 'embedding', index, embedding: v.map(x => x / n) }; });
  r.setHeader('content-type', 'application/json'); r.end(JSON.stringify({ object: 'list', data, model: 'stub', usage: { prompt_tokens: 1, total_tokens: 1 } })); }); }); return new Promise(ok => srv.listen(port, '127.0.0.1', () => ok(srv))); }
