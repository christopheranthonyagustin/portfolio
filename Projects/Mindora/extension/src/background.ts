import { FileQueue, postFile } from "./files";
import { CaptureQueue, isLoopback, postCapture } from "./queue";
import { chromeKV, getSettings, SEEN_KEY } from "./runtime";
import type { ExtMessage } from "./types";
import { vaultRequest, type VaultCheck, type VaultSaveResult, type VaultStatus } from "./vault";

/*
 * Background worker: owns the durable queue and is the only part of the extension that talks to the receiver.
 * Captured text goes only to the loopback receiver configured in the options page.
 */

const queue = new CaptureQueue(chromeKV);
const files = new FileQueue(chromeKV);
const ALARM = "mindora-flush";

async function flush(): Promise<number> {
  const s = await getSettings();
  const n = await queue.flush((p) => postCapture(s.receiverUrl, s.token, p));
  await files.flush((i) => postFile(s.receiverUrl, s.token, i));
  return n;
}

async function updateBadge(): Promise<void> {
  const st = await queue.status();
  const text = st.authProblem ? "!" : st.pending > 0 ? String(Math.min(st.pending, 99)) : "";
  await chrome.action.setBadgeText({ text });
  await chrome.action.setBadgeBackgroundColor({ color: st.authProblem ? "#b00020" : "#555555" });
}

chrome.runtime.onInstalled.addListener(() => {
  void chrome.alarms.create(ALARM, { periodInMinutes: 1 });
  void chrome.runtime.openOptionsPage();
});
chrome.runtime.onStartup.addListener(() => {
  void chrome.alarms.create(ALARM, { periodInMinutes: 1 });
  void flush().then(updateBadge);
});
chrome.alarms.onAlarm.addListener((a) => {
  if (a.name === ALARM) void flush().then(updateBadge);
});

chrome.runtime.onMessage.addListener((msg: ExtMessage, sender, reply) => {
  // Only this extension's own pages and content scripts may talk to the worker.
  if (sender.id !== chrome.runtime.id) return false;
  (async () => {
    switch (msg.type) {
      case "capture":
        await queue.enqueue(msg.payload);
        reply({ queued: true });
        await flush();
        await updateBadge();
        return;
      case "file":
        await files.add(msg);
        reply({ queued: true });
        await flush();
        return;
      case "file-link":
        await files.link(msg.provider, msg.sha256, msg.conversationId);
        reply({ queued: true });
        await flush();
        return;
      case "seen": {
        const seen = (await chromeKV.get<Record<string, unknown>>(SEEN_KEY)) ?? {};
        seen[msg.provider] = { at: Date.now(), turns: msg.turns, streaming: msg.streaming, outline: msg.outline };
        await chromeKV.set(SEEN_KEY, seen);
        reply({ ok: true });
        return;
      }
      case "status":
        reply(await queue.status());
        return;
      case "flush":
        await queue.retryNow();
        reply({ delivered: await flush() });
        await updateBadge();
        return;
      case "vault-status": {
        const s = await getSettings();
        reply(await vaultRequest<VaultStatus>(s.receiverUrl, s.token, "/v1/vault"));
        return;
      }
      case "vault-check": {
        const s = await getSettings();
        reply(await vaultRequest<VaultCheck>(s.receiverUrl, s.token, "/v1/vault/check", { path: msg.path }));
        return;
      }
      case "vault-save": {
        const s = await getSettings();
        reply(await vaultRequest<VaultSaveResult>(s.receiverUrl, s.token, "/v1/vault", { path: msg.path }));
        return;
      }
      case "test-connection": {
        let base: URL;
        try {
          base = new URL(msg.receiverUrl);
        } catch {
          reply({ ok: false, error: "Invalid URL" });
          return;
        }
        if (!isLoopback(base)) {
          reply({ ok: false, error: "The receiver must be on this computer (127.0.0.1 or localhost)." });
          return;
        }
        try {
          const health = await fetch(new URL("/v1/health", base));
          if (!health.ok) {
            reply({ ok: false, error: `Receiver answered ${health.status}` });
            return;
          }
          // An empty capture is rejected with 422 when the token is valid, 401 when it is not.
          const probe = await fetch(new URL("/v1/captures", base), {
            method: "POST",
            headers: { "content-type": "application/json", authorization: `Bearer ${msg.token}` },
            body: "{}",
          });
          reply(probe.status === 401 ? { ok: false, error: "Receiver is running but the token is wrong." } : { ok: true });
        } catch (e) {
          reply({ ok: false, error: `Receiver not reachable: ${e instanceof Error ? e.message : e}` });
        }
        return;
      }
    }
  })();
  return true; // async reply
});
