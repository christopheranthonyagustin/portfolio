// Two small local models: sentence vectors (the model AgentMemory uses for its "local" option) and a question/text relevance scorer. No network.
import { pathToFileURL } from 'node:url'; import { join } from 'node:path'; import { CACHE } from '../scripts/env.mjs';
const hf = await import(pathToFileURL(join(CACHE, 'notes-deps/node_modules/@huggingface/transformers/dist/transformers.node.mjs')).href);
Object.assign(hf.env, { allowRemoteModels: false, allowLocalModels: true, localModelPath: join(CACHE, 'models'), useFSCache: false, useBrowserCache: false });
const opt = { dtype: 'q8', device: 'cpu', local_files_only: true };
const extract = await hf.pipeline('feature-extraction', 'Xenova/all-MiniLM-L6-v2', opt);
const tok = await hf.AutoTokenizer.from_pretrained('Xenova/ms-marco-MiniLM-L-6-v2', opt), rank = await hf.AutoModelForSequenceClassification.from_pretrained('Xenova/ms-marco-MiniLM-L-6-v2', opt);
export const embed = async text => Float32Array.from((await extract(text, { pooling: 'mean', normalize: true })).data);
export const cosine = (a, b) => { let s = 0; for (let i = 0; i < a.length; i++) s += a[i] * b[i]; return s; };
export const relevance = async (q, texts) => texts.length ? Array.from((await rank(tok(texts.map(() => q), { text_pair: texts, padding: true, truncation: true }))).logits.data) : [];
