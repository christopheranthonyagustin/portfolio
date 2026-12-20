// PoC-only redactor. Layers: unfold hidden characters, decode encoded text, recognise credentials by the name next to them,
// by shape, by randomness and by wording, then personal data. Known token formats are only one small layer.
const S = '[REDACTED_SECRET]', P = '[REDACTED_PERSONAL]';
const KEY = String.raw`(?:pass(?:word|wd|phrase|code)|(?<![a-z])pass|pwd|(?:api|access|account|private|secret|signing|encryption|subscription)[_\- ]?key|secret|token|credentials?|(?<![a-z])auth(?:orization|entication)?|signature|(?<![a-z])sig)`;
const TYPES = /^(?:string|str|number|bool(?:ean)?|int|text|object|any|null|undefined|none|nil|true|false|yes|no|required|optional|missing|invalid|expired|wrong|empty|include|omit|same-origin|windows|basic|bearer|oauth2?|jwt|default|unknown|redacted|hidden|masked|changeme|todo|tbd|n\/a|input|varchar.*|nvarchar.*)$/i;
function harmless(raw) {
  const x = raw.replace(/^["'`\\]+|["'`\\;,.)]+$/g, '');
  if (!/[\p{L}\p{N}]/u.test(x)) return true;                                    // ****, ...
  if (/^(?:\[REDACTED|<[^>]*>?$|\$\{|\$\(|\$[A-Za-z_]\w*$|\$env:|%\w+%$|@\w+$|\{\{)/.test(x)) return true; // placeholders and variable references
  if (TYPES.test(x)) return true;
  if (/^[A-Za-z_$][\w$]*(?:\??\.[A-Za-z_$][\w$]*)+(?:\(.*)?$/.test(x) && !/\d{2,}/.test(x)) return true; // config.apiKey
  if (/^(?:new|await|return)$/.test(x) || /^[A-Za-z_][\w.]*\(/.test(x)) return true;  // function call
  return /^(?:[A-Z][a-z]+){2,}$/.test(x);                                           // CancellationToken
}
const classes = t => /[a-z]/.test(t) + /[A-Z]/.test(t) + /\d/.test(t) + /[^A-Za-z0-9]/.test(t);
const bits = t => { const f = {}; for (const c of t) f[c] = (f[c] ?? 0) + 1; return -Object.values(f).reduce((a, n) => a + n / t.length * Math.log2(n / t.length), 0); };
const passwordLike = t => t.length >= 6 && t.length <= 128 && /\d/.test(t) && /[A-Za-z]/.test(t) && classes(t) >= 3 && !/^v?\d+(?:\.\d+)+/.test(t) && !/[\\/]|::|\(|^\d{4}-\d\d/.test(t) && !/^[A-Z]{2,}[-\d]+$/.test(t) && !/^[\w-]+\.\w{1,4}(?::\d+)?$/.test(t);
const random = t => { if (t.length < 20 || /^[0-9a-f-]+$/i.test(t)) return false; const d = (t.match(/\d/g) ?? []).length, sw = (t.match(/[A-Za-z]\d|\d[A-Za-z]/g) ?? []).length; return /[a-z]/.test(t) && /[A-Z]/.test(t) && d >= 2 && sw >= 3 && bits(t) >= 3.6; };
const SHAPES = [
  /-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----|$)/g,
  /\b(?:sk|pk|rk|ak|whsec)[-_](?:live|test|proj|ant)?[-_]?[A-Za-z0-9][\w-]{15,}/g, /\bgh[a-z]_[A-Za-z0-9]{20,}/g, /\bgithub_pat_\w{20,}/g, /\bxox[a-z]-[\w-]{10,}/g,
  /\b(?:AKIA|ASIA)[0-9A-Z]{16}\b/gi, /\bAIza[\w-]{30,}/g, /\bGOCSPX-[\w-]{10,}/g, /\b1\/\/0[\w-]{20,}/g, /\b\d{8,10}:[\w-]{30,}/g, /\beyJ[\w-]{8,}\.[\w-]{8,}(?:\.[\w-]*)?/g, /\bnpm_[A-Za-z0-9]{30,}/g, /\bglpat-[\w-]{16,}/g, /\bSG\.[\w-]{16,}\.[\w-]{16,}/g, /\bdop_v1_[a-f0-9]{40,}/g,
];
function scan(t) {
  for (const r of SHAPES) t = t.replace(r, S);
  t = t.replace(/(\b[a-z][a-z0-9+.-]*:\/\/)[^\s/?#@"'<>]+@/gi, `$1${S}@`);
  // {"name":"DB_PASSWORD","value":"..."}
  t = t.replace(new RegExp(String.raw`(["'](?:name|key)["']\s*:\s*["'][\w.-]*${KEY}["']\s*,\s*["']value["']\s*:\s*)(["'])(?:(?!\2)[^\\]|\\.)*\2`, 'gi'), `$1$2${S}$2`);
  t = t.replace(/\b(authorization\s*[:=]\s*["']?(?:bearer|basic|token|digest|apikey)\s+)([^\s"',;]+)/gi, (m, a, b) => harmless(b) ? m : a + S);
  t = t.replace(/\b(bearer|basic)(\s+)([\w.~+/=-]{8,})/gi, (m, a, w, b) => /\d/.test(b) || classes(b) > 2 ? a + w + S : m);
  t = t.replace(/\b((?:set-)?cookie\s*:\s*)([^\n]+)/gi, (m, a, b) => a + b.replace(/=([^;\s]{8,})/g, `=${S}`));
  // name, separator, value (the value may be quoted, escaped, on the next line, wrapped, joined with + or spelled out)
  const VALUE = String.raw`(?:\\+"(?:(?!\\+")[\s\S])*\\+"|"(?:[^"\\]|\\.)*"(?:\s*\+\s*"(?:[^"\\]|\\.)*")*|'(?:[^'\\]|\\.)*'(?:\s*\+\s*'(?:[^'\\]|\\.)*')*|(?:\S ){5,}\S(?!\S)|[^\s,;&"'|<>(){}\[\]]+(?:\((?:[^()\n]*)\))?(?:\n[A-Za-z0-9+/=_-]{16,}(?!\S))*)`;
  t = t.replace(new RegExp(String.raw`(${KEY}\\*["']?(?:[ \t\u00a0]*(?:=>|->|:=|[:=])[ \t\u00a0]*(?:[|>][-+]?(?=[ \t]*\n))?(?:\\?\r?\n[ \t]*)?|[ \t]*\|[ \t]*|\t+))(${VALUE})`, 'gi'), (m, a, b) => harmless(b) ? m : a + S);
  t = t.replace(new RegExp(String.raw`(\s--?[\w-]*${KEY}[ =]+)("[^"]*"|'[^']*'|[^\s-]\S*)`, 'gi'), (m, a, b) => harmless(b) ? m : a + S);
  t = t.replace(/(\s(?:-u|--user)\s+["']?[^\s:"']+:)([^\s"']+)/g, `$1${S}`);
  // wording: a password-like word in a line that talks about credentials or signing in
  t = t.split('\n').map(line => /pass(?:word|wd|code|phrase)|\bpwd\b|secret|credential|\btoken\b|\bkeys?\b|log(?:ged|ging)?[ -]?in|sign(?:ed)?[ -]?in|\bauth/i.test(line)
    ? line.replace(/[^\s"'`,;()<>|]{6,}/g, w => { const core = w.replace(/[.:]+$/, ''); return !core.includes('REDACTED') && passwordLike(core) && !/[=:]/.test(core) ? S + w.slice(core.length) : w; })
      .replace(/\b((?:verification|one-time|login|security|otp|pin)\b[^\n\d]{0,25})(\d{4,8})\b/gi, `$1${S}`) : line.replace(/\b((?:verification|one-time|security) code\b[^\n\d]{0,15}|\botp\b[^\n\d]{0,15})(\d{4,8})\b/gi, `$1${S}`)).join('\n');
  // randomness, whatever the vendor
  t = t.replace(/(?<![\w-])(?!sha\d{3}-)[A-Za-z0-9+_=-]{20,}/g, w => random(w) ? S : w);
  // personal data
  t = t.replace(/(?<![\w.+-])[\w.+-]{1,64}@[\w-]{1,63}(?:\.[\w-]{1,63})+/g, (m, i) => /[/@]$/.test(t.slice(0, i)) || /^[\w.+-]+@\d/.test(m) ? m : P);
  t = t.replace(/(?<![\w.-])(?:\d[ -]?){12,18}\d(?![\w-])/g, m => { const d = m.replace(/\D/g, ''); let n = 0; [...d].reverse().forEach((c, i) => { let x = +c; if (i % 2) { x *= 2; if (x > 9) x -= 9; } n += x; }); return n % 10 ? m : P; });
  t = t.replace(/(?<![\w.-])(?:\+\d{1,3}[ -]?(?:\(?\d{2,4}\)?[ -]?){2,4}\d{2,4}|0\d{2,3}[ -]\d{3}[ -]\d{4})(?![\w-])/g, P);
  t = t.replace(/(?:\p{Lu}\p{Ll}+ ){1,3}\p{Lu}\p{Ll}+(?=,? (?:born|DOB))|(?<=\b(?:born|DOB:?)(?: on)? )[\w ,/-]*\d{4}/gu, P);
  return t;
}
const printable = t => t.length >= 6 && /^[\x09\x0a\x0d\x20-\x7e]+$/.test(t);
function decoded(t) { // replace an encoded run when its decoded form contains something to remove
  const hit = d => printable(d) && scan(d) !== d;
  t = t.replace(/(?<![\w.~+%-])[\w.~+-]{0,256}(?:%[0-9a-f]{2}[\w.~+-]{0,256})+/gi, w => { try { return hit(decodeURIComponent(w)) ? S : w; } catch { return w; } });
  t = t.replace(/(?<![\w])(?:[0-9a-f]{2}){8,}(?![\w])/gi, w => hit(Buffer.from(w, 'hex').toString('latin1')) ? S : w);
  return t.replace(/(?<![\w+/])[A-Za-z0-9+/_-]{12,}={0,2}(?![\w+/])/g, w => hit(Buffer.from(w, 'base64').toString('latin1')) ? S : w);
}
export function redact(input) {
  if (typeof input !== 'string' || input.length < 4) return input;
  let t = input.replace(/<private(?=\s|>)[^>]*>[\s\S]*?(?:<\/private\s*>|$)/gi, '[REDACTED]');
  const LOOK = { 'а': 'a', 'е': 'e', 'о': 'o', 'р': 'p', 'с': 'c', 'ѕ': 's', 'і': 'i', 'х': 'x', 'у': 'y', 'κ': 'k', 'ο': 'o', 'α': 'a' };
  const open = t.replace(/\\u([0-9a-f]{4})/gi, (m, h) => { const c = parseInt(h, 16); return c > 31 && c < 127 && c !== 34 && c !== 92 ? String.fromCharCode(c) : m; }).replace(/[\u0370-\u04ff]/g, c => LOOK[c] ?? c).replace(/[\u200b-\u200f\u2060-\u2064\ufeff\u00ad]/g, '').normalize('NFKC');
  if (open !== t && scan(decoded(open)) !== open) t = open;
  return scan(decoded(t));
}
export const hasSecret = t => typeof t === 'string' && redact(t) !== t;
export function redactDeep(v) { if (typeof v === 'string') return redact(v); if (Array.isArray(v)) return v.map(redactDeep);
  if (v && typeof v === 'object') return Object.fromEntries(Object.entries(v).map(([k, x]) => [redact(k), typeof x === 'string' && new RegExp(KEY + '$', 'i').test(k) && !harmless(x) ? S : redactDeep(x)])); return v; }
