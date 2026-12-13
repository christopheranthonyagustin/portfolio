// Verifies that an encryption key can decrypt an n8n database, read-only. Prints counts only, never key or plaintext.
// Usage: set N8N_VERIFY_KEY in the environment, then: node n8n-verify-key.js <path to database.sqlite>
// Exit 0: verified (or no encrypted data yet, printed as "empty"); 1: wrong key or undecryptable data; 2: usage/IO error.
// Formats follow n8n-core 2.50 (dist/encryption): DEKs in deployment_key are AES-256-GCM wrapped with sha256(instance key);
// credentials are "<keyId>:<ciphertext>" (DEK + its algorithm) or legacy unprefixed AES-256-CBC with the instance key.
'use strict';
const crypto = require('crypto');
const fs = require('fs');
const out = (s) => process.stdout.write(s + '\n');
const key = process.env.N8N_VERIFY_KEY;
const dbPath = process.argv[2];
if (!key || !dbPath) { out('verify: usage error'); process.exit(2); }
if (!fs.existsSync(dbPath)) { out('verify: empty (no database yet)'); process.exit(0); }

function cbcDecrypt(data, k) {
  const input = Buffer.from(data, 'base64');
  if (input.length < 16 || input.subarray(0, 8).toString('latin1') !== 'Salted__') throw new Error('not cbc');
  const salt = input.subarray(8, 16);
  const password = Buffer.concat([Buffer.from(k, 'binary'), salt]);
  const h1 = crypto.createHash('md5').update(password).digest();
  const h2 = crypto.createHash('md5').update(Buffer.concat([h1, password])).digest();
  const iv = crypto.createHash('md5').update(Buffer.concat([h2, password])).digest();
  const d = crypto.createDecipheriv('aes-256-cbc', Buffer.concat([h1, h2]), iv);
  return Buffer.concat([d.update(input.subarray(16)), d.final()]).toString('utf8');
}
function gcmDecrypt(data, hexKey) {
  const k = Buffer.from(hexKey, 'hex');
  if (k.length !== 32) throw new Error('gcm key length');
  const buf = Buffer.from(data, 'base64');
  if (buf.length < 49 || buf[0] !== 1) throw new Error('not gcm');
  const salt = buf.subarray(1, 33), tag = buf.subarray(33, 49), ct = buf.subarray(49);
  const derived = Buffer.from(crypto.hkdfSync('sha256', k, salt, 'n8n-encryption-v1', 44));
  const d = crypto.createDecipheriv('aes-256-gcm', derived.subarray(0, 32), derived.subarray(32), { authTagLength: 16 });
  d.setAuthTag(tag);
  return Buffer.concat([d.update(ct), d.final()]).toString('utf8');
}
const decryptWith = (alg, data, k) => (alg === 'aes-256-gcm' ? gcmDecrypt(data, k) : cbcDecrypt(data, k));

let db;
try { const { DatabaseSync } = require('node:sqlite'); db = new DatabaseSync(dbPath, { readOnly: true }); }
catch (e) { out('verify: cannot open database (' + e.code + ')'); process.exit(2); }
const hasTable = (t) => !!db.prepare("select 1 from sqlite_master where type='table' and name=?").get(t);

const wrapKey = crypto.createHash('sha256').update(key).digest('hex');
const deks = new Map();
let dekOk = 0, dekBad = 0;
if (hasTable('deployment_key')) {
  for (const r of db.prepare("select id, value, algorithm from deployment_key where type='data_encryption'").all()) {
    try { deks.set(r.id, { alg: r.algorithm, key: gcmDecrypt(r.value, wrapKey) }); dekOk++; } catch { dekBad++; }
  }
}
let credOk = 0, credBad = 0;
if (hasTable('credentials_entity')) {
  for (const r of db.prepare('select data from credentials_entity').all()) {
    try {
      const data = String(r.data); const i = data.indexOf(':');
      let plain;
      if (i > 0 && /^[A-Za-z0-9]{8,64}$/.test(data.slice(0, i))) {
        const dk = deks.get(data.slice(0, i)); if (!dk) throw new Error('dek missing');
        plain = decryptWith(dk.alg, data.slice(i + 1), dk.key);
      } else plain = cbcDecrypt(data, key);
      JSON.parse(plain); credOk++;
    } catch { credBad++; }
  }
}
db.close();
const summary = `data keys ${dekOk}/${dekOk + dekBad}, credentials ${credOk}/${credOk + credBad}`;
if (dekBad || credBad) { out('verify: FAILED: ' + summary); process.exit(1); }
out((dekOk + credOk === 0 ? 'verify: empty (no encrypted data yet): ' : 'verify: OK: ') + summary);
process.exit(0);
