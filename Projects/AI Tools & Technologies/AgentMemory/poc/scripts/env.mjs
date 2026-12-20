// Clean environment for every PoC process: own home folder, no inherited keys, no route to the internet unless allowed.
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
export const POC = dirname(dirname(fileURLToPath(import.meta.url)));
export const CACHE = join(POC, '.cache'); // ".cache" is on Mindora's list of excluded folder names
export function cleanEnv(variant = 'baseline', { online = false } = {}) {
  const home = join(CACHE, variant === 'setup' ? 'home' : `home-${variant}`);
  const e = { SystemRoot: process.env.SystemRoot, SystemDrive: 'C:', ComSpec: process.env.ComSpec, PATHEXT: '.COM;.EXE;.BAT;.CMD',
    PATH: [dirname(process.execPath), `${process.env.SystemRoot}\\System32`, `${process.env.SystemRoot}\\System32\\WindowsPowerShell\\v1.0`].join(';'),
    NUMBER_OF_PROCESSORS: process.env.NUMBER_OF_PROCESSORS, PROCESSOR_ARCHITECTURE: process.env.PROCESSOR_ARCHITECTURE, OS: 'Windows_NT',
    HOME: home, USERPROFILE: home, APPDATA: join(home, 'AppData', 'Roaming'), LOCALAPPDATA: join(home, 'AppData', 'Local'),
    TEMP: join(home, 'AppData', 'Local', 'Temp'), TMP: join(home, 'AppData', 'Local', 'Temp'),
    npm_config_cache: join(CACHE, 'npm'), npm_config_update_notifier: 'false', npm_config_fund: 'false', npm_config_audit: 'false',
    III_TELEMETRY_ENABLED: 'false', CI: '1', NO_COLOR: '1' };
  if (!online) Object.assign(e, { HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9', ALL_PROXY: 'http://127.0.0.1:9', NO_PROXY: 'localhost,127.0.0.1,::1' });
  return e;
}
