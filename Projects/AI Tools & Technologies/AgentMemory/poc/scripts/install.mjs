import { spawnSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { cleanEnv, CACHE } from './env.mjs';
const dir = join(CACHE, 'app-baseline'); mkdirSync(dir, { recursive: true });
const env = cleanEnv('setup', { online: true }); for (const k of ['APPDATA', 'LOCALAPPDATA', 'TEMP']) mkdirSync(env[k], { recursive: true });
const r = spawnSync('npm.cmd', ['install', '--prefix', `"${dir}"`, '--omit=optional', '--legacy-peer-deps', '--ignore-scripts', '--save-exact', '@agentmemory/agentmemory@0.9.38'], { cwd: dir, env, shell: true, encoding: 'utf8' });
console.log(r.stdout.slice(-600), r.stderr.slice(-900), r.status);
