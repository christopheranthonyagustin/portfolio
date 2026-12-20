// Builds the improved PoC copy from the untouched baseline install. Every change is listed here; the baseline folder is never edited.
import { cpSync, readFileSync, writeFileSync, rmSync, existsSync } from 'node:fs'; import { join } from 'node:path'; import { CACHE, POC } from './env.mjs';
const from = join(CACHE, 'app-baseline'), to = join(CACHE, 'app-improved'); if (existsSync(to)) rmSync(to, { recursive: true }); cpSync(from, to, { recursive: true });
const dist = join(to, 'node_modules/@agentmemory/agentmemory/dist'); cpSync(join(POC, 'lib/redactor.mjs'), join(dist, 'poc-redactor.mjs'));
let t = readFileSync(join(dist, 'index.mjs'), 'utf8'); const edit = (name, a, b) => { const n = t.split(a).length - 1; if (n !== 1) throw Error(`${name}: expected 1 match, found ${n}`); t = t.replace(a, () => b); console.log('changed:', name); };
edit('1 load the PoC redactor', 'import { createRequire } from "node:module";', 'import { createRequire } from "node:module";\nimport { redact as pocRedact, redactDeep as pocDeep, hasSecret as pocHas } from "./poc-redactor.mjs";');
edit('2 one redactor for all existing calls', 'function stripSecrets(input) {', 'function stripSecrets(input) {\n\treturn pocRedact(input);');
// Gateway: every HTTP handler gets cleaned input. Identifiers that contain a secret are refused, because masking them would merge records.
edit('3 gateway', 'const sdk = withWriteScrubbing(withRegistrationDefaults(registerWorker(config.engineUrl, {', `const pocIds = ["sessionId", "eventId", "project", "agentId", "callerAgentId", "memoryId", "sha"];
	const pocGate = (inner) => new Proxy(inner, { get(target, prop) { const value = Reflect.get(target, prop, target); if (typeof value !== "function") return value; if (prop !== "registerFunction") return value.bind(target);
		return (id, handler, ...rest) => typeof handler === "function" && id.startsWith("api::") ? value.call(target, id, async (req, ...more) => {
			if (req && typeof req === "object") { const bad = [req.body, req.query_params].flatMap((o) => o && typeof o === "object" ? pocIds.filter((k) => pocHas(o[k])) : []);
				if (bad.length) return { status_code: 400, body: { error: "identifier contains a secret or personal data: " + bad.join(", ") } };
				req = { ...req, ...req.body !== void 0 ? { body: pocDeep(req.body) } : {}, ...req.query_params ? { query_params: pocDeep(req.query_params) } : {} }; }
			return handler(req, ...more); }, ...rest) : value.call(target, id, handler, ...rest); } });
	const sdk = pocGate(withWriteScrubbing)(withRegistrationDefaults(registerWorker(config.engineUrl, {`.replace('pocGate(withWriteScrubbing)(', 'pocGate(withWriteScrubbing('));
edit('3b gateway, closing bracket', '\t\t\tframework: "iii-sdk"\n\t\t}\n\t})));', '\t\t\tframework: "iii-sdk"\n\t\t}\n\t}))));');
// Storage boundary: second check on everything written, whatever route it came by. Index shards and settings are machine data.
edit('4 storage, set', '\tasync set(scope, key, value) {', '\tasync set(scope, key, value) {\n\t\tif (!/^mem:(?:index|config|health|metrics)/.test(scope)) value = pocDeep(value);');
edit('5 storage, update', '\tasync update(scope, key, ops) {', '\tasync update(scope, key, ops) {\n\t\tif (!/^mem:(?:index|config|health|metrics)/.test(scope)) ops = ops.map((op) => "value" in op ? { ...op, value: pocDeep(op.value) } : op);');
edit('6 embedding boundary', 'function setEmbeddingProvider(provider) {', 'function setEmbeddingProvider(provider) {\n\tif (provider && !provider.pocWrapped) { const one = provider.embed.bind(provider), many = provider.embedBatch.bind(provider); provider.embed = (x) => one(pocRedact(x)); provider.embedBatch = (x) => many(x.map(pocRedact)); provider.pocWrapped = true; }');
edit('7 audit keeps no search text', 'function auditQueryDetails(query) {', 'function auditQueryDetails(query) {\n\treturn { query: "[not kept]", queryLength: query.length };');
// Deletion: also remove earlier versions, the session text copied from the event, linked commits, lessons and remembered searches.
edit('8 forget, earlier versions', '\t\t\t\tdeletedMemoryIds.push(memoryId);', `\t\t\t\tconst older = [...mem.supersedes ?? [], mem.parentId].filter(Boolean), seenOld = new Set([memoryId]);
				while (older.length) { const oldId = older.pop(); if (seenOld.has(oldId)) continue; seenOld.add(oldId); const old = await kv.get(KV.memories, oldId); if (!old) continue; older.push(...old.supersedes ?? [], ...old.parentId ? [old.parentId] : []); await kv.delete(KV.memories, oldId); getSearchIndex().remove(oldId); vectorIndexRemove(oldId); await deleteAccessLog(kv, oldId); deletedMemoryIds.push(oldId); }
				deletedMemoryIds.push(memoryId);`);
edit('9 forget, session text', '\t\t\tdeletedObservationIds.push(obsId);\n\t\t\tgetSearchIndex().remove(obsId);', `\t\t\tdeletedObservationIds.push(obsId);
			const pocSession = await kv.get(KV.sessions, sessionId); if (pocSession) { for (const k of ["firstPrompt", "summary", "title", "fallbackTitle", "titleAt"]) delete pocSession[k]; await kv.set(KV.sessions, sessionId, pocSession); }
			await kv.delete(KV.capturePrompts, sessionId).catch(() => {}); await kv.delete(KV.summaries, sessionId).catch(() => {});
			getSearchIndex().remove(obsId);`);
edit('10 forget, linked records', '\t\tif (deletedObservationIds.length > 0) await deleteFacetsForTargets(kv, deletedObservationIds, {', `\t\tif (data.sessionId && deletedSession) {
			for (const row of await kv.list(KV.commits).catch(() => [])) if (row?.sessionIds?.includes(data.sessionId)) { if (row.sessionIds.length === 1) await kv.delete(KV.commits, row.sha); }
			for (const row of await kv.list(KV.lessons).catch(() => [])) if (row?.sourceIds?.includes(data.sessionId)) { if (row.sourceIds.length === 1) await kv.delete(KV.lessons, row.id); }
		}
		for (const row of await kv.list(KV.recentSearches).catch(() => [])) if (row?.sessionId) await kv.delete(KV.recentSearches, row.sessionId);
		if (deletedObservationIds.length > 0) await deleteFacetsForTargets(kv, deletedObservationIds, {`);
writeFileSync(join(dist, 'index.mjs'), t);
