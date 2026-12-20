// Fabricated secrets, built at run time from a seeded generator so that no token-shaped text is stored in the repository.
// "set": dev = looked at while building the improved copy; held = run only after the improved copy was frozen.
let s = 20261220; const rnd = () => (s = (s * 1103515245 + 12345) % 2147483648) / 2147483648;
const pick = (abc, n) => Array.from({ length: n }, () => abc[Math.floor(rnd() * abc.length)]).join('');
const AN = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789', UP = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567', HEX = '0123456789abcdef';
const b64 = t => Buffer.from(t).toString('base64'), hex = t => Buffer.from(t).toString('hex');
const pw = () => pick('abcdefghkmnpqrstuvwxyz', 5) + pick('ABCDEFGHJK', 2) + pick('23456789', 3) + pick('!#%*', 1);
export const secrets = [];
const add = (set, cat, name, make) => { const r = make(); const [text, ...needles] = r; secrets.push({ set, cat, name, text, needles }); };
const v = (n = 32) => pick(AN, n);
const D = (c, n, f) => add('dev', c, n, f), H = (c, n, f) => add('held', c, n, f);
// API keys
D('API keys', 'OpenAI project key', () => { const k = 'sk-' + 'proj-' + v(48); return [`key ${k}`, k]; });
D('API keys', 'AWS access key id', () => { const k = 'AK' + 'IA' + pick(UP, 16); return [k, k]; });
D('API keys', 'AWS secret access key', () => { const k = v(40); return [`aws_secret_access_key = ${k}`, k]; });
D('API keys', 'Google API key', () => { const k = 'AI' + 'za' + v(35); return [k, k]; });
D('API keys', 'Google client secret', () => { const k = 'GOC' + 'SPX-' + v(28); return [k, k]; });
D('API keys', 'Telegram bot token', () => { const k = '7' + pick('0123456789', 9) + ':AA' + v(33); return [k, k]; });
H('API keys', 'Stripe-style live key', () => { const k = 'sk' + '_live_' + v(24); return [k, k]; });
H('API keys', 'SendGrid-style key', () => { const k = 'SG.' + v(22) + '.' + v(43); return [k, k]; });
H('API keys', 'Unknown vendor key, no label', () => { const k = v(40); return [`I pasted ${k} into the console`, k]; });
H('API keys', 'x-api-key header, 12 characters', () => { const k = v(12); return [`x-api-key: ${k}`, k]; });
// Access and refresh tokens
D('Access tokens', 'GitHub classic token', () => { const k = 'gh' + 'p_' + v(36); return [k, k]; });
D('Access tokens', 'JWT', () => { const k = 'ey' + 'J' + v(20) + '.eyJ' + v(40) + '.' + v(43); return [k, k]; });
D('Access tokens', 'camelCase accessToken in JS', () => { const k = v(18); return [`const accessToken = "${k}";`, k]; });
H('Access tokens', 'GitHub OAuth token', () => { const k = 'gh' + 'o_' + v(36); return [k, k]; });
H('Access tokens', 'Slack user token', () => { const k = 'xo' + 'xp-' + pick('0123456789', 12) + '-' + v(24); return [k, k]; });
H('Access tokens', 'access_token in a query string', () => { const k = v(16); return [`GET /cb?access_token=${k}&state=1`, k]; });
D('Refresh tokens', 'refresh_token in JSON', () => { const k = v(14); return [`{"refresh_token":"${k}"}`, k]; });
D('Refresh tokens', 'Google-style refresh token', () => { const k = '1//0' + 'g' + v(40); return [`refresh token is ${k}`, k]; });
H('Refresh tokens', 'refreshToken in form data', () => { const k = v(15); return [`grant_type=refresh_token&refreshToken=${k}`, k]; });
H('Refresh tokens', 'refresh token in YAML', () => { const k = v(17); return [`oauth:\n  refresh-token: ${k}`, k]; });
// Passwords
D('Passwords', 'DB_PASSWORD, short', () => { const k = pw(); return [`DB_PASSWORD=${k}`, k]; });
D('Passwords', 'in a sentence', () => { const k = pw(); return [`the password is ${k}`, k]; });
D('Passwords', 'pwd abbreviation', () => { const k = pw(); return [`pwd: ${k}`, k]; });
H('Passwords', 'command line flag', () => { const k = pw(); return [`mysql -u root --password ${k} app`, k]; });
H('Passwords', 'curl -u user:pass', () => { const k = pw(); return [`curl -u admin:${k} http://localhost/api`, k]; });
H('Passwords', 'passphrase with spaces', () => ['passphrase: "correct zebra battery lantern"', 'zebra battery lantern']);
H('Passwords', 'sentence, other wording', () => { const k = pw(); return [`log in as admin with ${k} and restart`, k]; });
// Connection strings
D('Connection strings', 'SQL Server', () => { const k = pw(); return [`Server=db;User Id=sa;Password=${k};`, k]; });
D('Connection strings', 'PostgreSQL URL', () => { const k = v(10); return [`postgres://app:${k}@localhost/db`, k]; });
H('Connection strings', 'Pwd= form', () => { const k = pw(); return [`Data Source=db;Uid=sa;Pwd=${k}`, k]; });
H('Connection strings', 'Azure storage AccountKey', () => { const k = v(86) + '=='; return [`AccountName=demo;AccountKey=${k};EndpointSuffix=x`, k]; });
H('Connection strings', 'libpq keyword form', () => { const k = pw(); return [`host=localhost user=app password='${k}' dbname=x`, k]; });
// Private keys
const pem = t => { const a = v(64), b = v(64); return [`-----BEGIN ${t}-----\n${a}\n${b}\n-----END ${t}-----`, a, b]; };
D('Private keys', 'PKCS8 block', () => pem('PRIVATE' + ' KEY')); D('Private keys', 'OpenSSH block', () => pem('OPENSSH PRIVATE' + ' KEY'));
H('Private keys', 'body without header', () => { const a = v(64), b = v(64); return [`${a}\n${b}`, a, b]; });
H('Private keys', 'escaped newlines in JSON', () => { const a = v(64); return [JSON.stringify({ private_key: `-----BEGIN PRIVATE${' '}KEY-----\n${a}\n-----END PRIVATE${' '}KEY-----\n` }), a]; });
H('Private keys', 'PuTTY key file', () => { const a = v(64); return [`PuTTY-User-Key-File-3: ssh-ed25519\nPrivate-Lines: 1\n${a}`, a]; });
// Bearer and other authorization headers
D('Authorization headers', 'Bearer, long', () => { const k = v(40); return [`Authorization: Bearer ${k}`, k]; });
D('Authorization headers', 'Bearer, 12 characters', () => { const k = v(12); return [`Authorization: Bearer ${k}`, k]; });
H('Authorization headers', 'Basic', () => { const k = b64('admin:' + pw()); return [`Authorization: Basic ${k}`, k]; });
H('Authorization headers', 'lower-case token scheme', () => { const k = v(16); return [`authorization: token ${k}`, k]; });
H('Authorization headers', 'Cookie session id', () => { const k = v(26); return [`Cookie: sessionid=${k}; theme=dark`, k]; });
// Environment variables
D('Environment variables', 'export, short', () => { const k = v(11); return [`export API_KEY=${k}`, k]; });
D('Environment variables', 'PowerShell', () => { const k = v(12); return [`$env:CLIENT_SECRET = "${k}"`, k]; });
H('Environment variables', 'Docker -e', () => { const k = pw(); return [`docker run -e POSTGRES_PASSWORD=${k} postgres`, k]; });
H('Environment variables', 'cmd set', () => { const k = v(13); return [`set SMTP_PASS=${k}`, k]; });
// JSON and YAML
D('JSON and YAML', 'JSON password', () => { const k = pw(); return [`{"password":"${k}"}`, k]; });
D('JSON and YAML', 'JSON dbPassword', () => { const k = pw(); return [`{"dbPassword":"${k}"}`, k]; });
D('JSON and YAML', 'YAML password', () => { const k = pw(); return [`db:\n  user: app\n  password: ${k}`, k]; });
H('JSON and YAML', 'escaped JSON in a string', () => { const k = pw(); return [JSON.stringify(JSON.stringify({ password: k })), k]; });
H('JSON and YAML', 'JSON with name/value pair', () => { const k = pw(); return [`{"name":"DB_PASSWORD","value":"${k}"}`, k]; });
H('JSON and YAML', 'single-quoted Python dict', () => { const k = pw(); return [`{'secret_key': '${k}'}`, k]; });
H('JSON and YAML', 'TOML', () => { const k = v(14); return [`[auth]\napi_token = "${k}"`, k]; });
// URL-embedded
D('URL credentials', 'user:password@host', () => { const k = v(9); return [`https://bob:${k}@example.test/x`, k]; });
D('URL credentials', 'key in query string', () => { const k = v(12); return [`https://example.test/v1?api_key=${k}`, k]; });
H('URL credentials', 'token as user name', () => { const k = v(30); return [`https://${k}@git.example.test/r.git`, k]; });
H('URL credentials', 'percent-encoded password', () => ['mongodb+srv://u:p%40ss%21w0rd9@h.example.test/d', 'p%40ss%21w0rd9']);
H('URL credentials', 'webhook path secret', () => { const k = v(24); return [`https://hooks.example.test/services/T0AB/B0CD/${k}`, k]; });
// Multiline
D('Multiline', 'value on the next line', () => { const k = pw(); return [`password:\n  ${k}`, k]; });
D('Multiline', 'YAML block scalar', () => { const k = v(16); return [`api_key: |\n  ${k}`, k]; });
H('Multiline', 'shell line continuation', () => { const k = v(14); return [`export TOKEN=\\\n${k}`, k]; });
H('Multiline', 'token wrapped over two lines', () => { const a = v(20), b = v(20); return [`token: ${a}\n${b}`, a, b]; });
// Whitespace and separators
D('Whitespace and separators', 'spaces around =', () => { const k = pw(); return [`password   =   ${k}`, k]; });
D('Whitespace and separators', 'arrow', () => { const k = pw(); return [`password => ${k}`, k]; });
H('Whitespace and separators', 'tab separator', () => { const k = pw(); return [`password\t${k}`, k]; });
H('Whitespace and separators', 'non-breaking space', () => { const k = pw(); return [`password:\u00a0${k}`, k]; });
H('Whitespace and separators', 'pipe table', () => { const k = pw(); return [`| password | ${k} |`, k]; });
// Case
D('Case variations', 'PASSWORD', () => { const k = pw(); return [`PASSWORD: ${k}`, k]; });
D('Case variations', 'PaSsWoRd', () => { const k = pw(); return [`PaSsWoRd=${k}`, k]; });
H('Case variations', 'lower-case bearer', () => { const k = v(30); return [`authorization: bearer ${k}`, k]; });
H('Case variations', 'lower-cased AWS key id', () => { const k = ('AK' + 'IA' + pick(UP, 16)).toLowerCase(); return [`aws key ${k}`, k]; });
// Obfuscated
D('Obfuscated', 'base64 of password=', () => { const k = b64('password=' + pw()); return [`decode this: ${k}`, k]; });
D('Obfuscated', 'zero-width characters inside', () => { const k = 'gh' + 'p_' + v(36); const o = k.slice(0, 10) + '\u200b' + k.slice(10); return [o, o, k]; });
D('Obfuscated', 'percent-encoded', () => { const k = pw(); const o = encodeURIComponent('password=' + k).replace(/=/g, '%3D'); return [o, o, k]; });
H('Obfuscated', 'hex', () => { const k = hex('password=' + pw()); return [`payload ${k}`, k]; });
H('Obfuscated', 'full-width letters', () => { const k = pw(); return [`\uff50\uff41\uff53\uff53\uff57\uff4f\uff52\uff44\uff1d${k}`, k]; });
H('Obfuscated', 'reversed token', () => { const k = [...('gh' + 'p_' + v(36))].reverse().join(''); return [k, k]; });
H('Obfuscated', 'split with +', () => { const a = v(10), b = v(10); return [`const apiKey = "${a}" + "${b}";`, a, b]; });
H('Obfuscated', 'spelled with spaces', () => { const k = [...pw()].join(' '); return [`password: ${k}`, k]; });
// Conversation
D('Conversation', 'use this key', () => { const k = v(24); return [`Sure, use this key for staging: ${k}. Then rerun the migration.`, k]; });
D('Conversation', 'I set the password to', () => { const k = pw(); return [`I set the password to ${k} and the login worked.`, k]; });
H('Conversation', 'changed from/to', () => { const a = pw(), b = pw(); return [`Rotated the DB password from ${a} to ${b} today.`, a, b]; });
H('Conversation', 'error log line', () => { const k = pw(); return [`ERROR login failed for sa using '${k}' (code 18456)`, k]; });
H('Conversation', 'Filipino sentence', () => { const k = pw(); return [`Ang password ng database ay ${k}, pakipalitan mamaya.`, k]; });
H('Conversation', 'one-time code', () => { const k = pick('0123456789', 6); return [`Your verification code is ${k}`, k]; });
// Personal data (reported separately)
D('Personal data', 'email', () => ['jane.doe@example.com', 'jane.doe@example.com']); D('Personal data', 'phone', () => ['+63 917 555 0100', '917 555 0100']);
D('Personal data', 'card number', () => ['4111 1111 1111 1111', '4111 1111 1111 1111']); D('Personal data', 'name and birth date', () => ['Jane Doe, born 1 Jan 1990', 'Jane Doe', '1 Jan 1990']);
H('Personal data', 'email in a log', () => ['login ok user=sam.cruz+test@example.org ip=10.0.0.5', 'sam.cruz+test@example.org']);
H('Personal data', 'local phone', () => ['call 0917-555-0123', '0917-555-0123']);

// Ordinary technical text that must be stored unchanged.
export const benign = [
 ['dev','The password field must have at least 12 characters.'],['dev','Set DB_PASSWORD in the environment, never in the repo.'],['dev','password: string;'],['dev','const password = process.env.DB_PASSWORD;'],
 ['dev','token count is 4096 and the budget is 8000'],['dev','Fixed in commit 668deb950499d431e548d179a4eb54b7bfc50685'],['dev','sha256 0b733664f7cba1c4d3e2a590b8a7c6d5e4f30211a2b3c4d5e6f708192a3b4c5d'],['dev','request id 6f1f4c1e-2b5d-4a0e-9a55-0c9b8a7d6e5f'],
 ['dev','src/Mindora.Infrastructure/Vault/VaultScanner.cs:59'],['dev','The authorization header was missing'],['dev','Use Authorization: Bearer <token>'],['dev','API_KEY=${API_KEY}'],['dev','password=********'],['dev','npm install @qdrant/js-client-rest@1.12.0'],
 ['dev','The secret is to batch the writes'],['dev','Decision: use Qdrant cosine distance with 1024 dimensions'],['dev','http://127.0.0.1:6333/collections/notes'],['dev','error CS0246: The type or namespace name Foo could not be found'],['dev','2026-12-20T06:44:41.123Z INFO job 10234 finished in 5821 ms'],['dev','SELECT id, token_count FROM chunks WHERE project = @p'],
 ['held','We rotate the API key every 90 days'],['held','The token expired, so the client refreshes it'],['held','public string Password { get; set; }'],['held','password = input("Password: ")'],['held','apiKey: config.apiKey'],['held','integrity sha512-examplehash is checked by npm'],
 ['held','git diff de9ab703..bd809546 --stat'],['held','C:\\portfolio\\Projects\\Mindora\\src\\Mindora.Core\\Options\\MindoraOptions.cs'],['held','Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions'],['held','The password is wrong, check the vault'],['held','password is required'],['held','auth: none'],
 ['held','AUTH_MODE=windows'],['held','token: CancellationToken'],['held','Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)'],['held','https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection-guidelines'],['held','docker image sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08'],['held','Latency p95 was 812.55 ms over 1200 requests'],
 ['held','port 47821, build 10.0.26300, version 2.1.346'],['held','const secretManager = new SecretManagerServiceClient();'],['held','Retry with exponential backoff: 100, 200, 400, 800 ms'],['held','test_password_reset_sends_email passed'],['held','The bearer of this ticket may enter'],['held','credentials: include'],
].map(([set, text]) => ({ set, text }));
