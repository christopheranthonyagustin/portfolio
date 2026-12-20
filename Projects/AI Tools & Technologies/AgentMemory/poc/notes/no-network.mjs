// Loaded first: refuses every connection and name lookup that is not to this computer. Covers Node code, not native add-ons.
import net from 'node:net'; import dns from 'node:dns'; import { syncBuiltinESMExports } from 'node:module';
const local = h => !h || /^(?:localhost|127\.0\.0\.1|::1)$/i.test(h); const real = net.Socket.prototype.connect;
net.Socket.prototype.connect = function (...a) { const o = Array.isArray(a[0]) ? a[0][0] : a[0]; const h = typeof o === 'object' ? o.host : typeof a[1] === 'string' ? a[1] : undefined; if (!local(h) || o?.path) throw Error('outside connection refused: ' + (h ?? 'pipe')); return real.apply(this, a); };
const lk = dns.lookup; dns.lookup = (h, ...r) => local(h) ? lk(h, ...r) : r.at(-1)(Error('name lookup refused: ' + h)); syncBuiltinESMExports();
