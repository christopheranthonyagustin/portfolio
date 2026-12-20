// Takes AgentMemory's own keyword and vector index classes out of the installed 0.9.38 package, unchanged, so they run without its engine.
import { readFileSync } from 'node:fs'; import { join } from 'node:path'; import { CACHE } from '../scripts/env.mjs';
const t = readFileSync(join(CACHE, 'app-baseline/node_modules/@agentmemory/agentmemory/dist/index.mjs'), 'utf8');
const region = n => { const a = t.indexOf(`//#region src/state/${n}.ts`); if (a < 0) throw Error('region ' + n); return t.slice(a, t.indexOf('//#endregion', a)); };
export const { SearchIndex, VectorIndex } = new Function('require', 'logger', ['search-layer', 'cjk-segmenter', 'stemmer', 'synonyms', 'search-index', 'vector-index'].map(region).join('\n').replace('createRequire(import.meta.url)', 'require') + '\nreturn { SearchIndex, VectorIndex };')(() => { throw Error('not available'); }, { warn() {}, info() {} });
