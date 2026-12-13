import { adapterFor } from "./adapters";
import { buildPayload, CompletionTracker } from "./capture";
import { browserName, getSettings } from "./runtime";
import type { Provider } from "./types";
import { layoutOutline } from "./dom";
import { filesFromEvent, isTemporaryId, sha256Hex, toBase64, wanted } from "./files";

/*
 * Content script: watches the visible conversation and hands completed turns to the background worker.
 * It never reads cookies, storage, network traffic or hidden page data, and never sends anything itself.
 */

const tracker = new CompletionTracker(2500);
let scheduled: ReturnType<typeof setTimeout> | undefined;
let lastUrl = location.href;

async function evaluate(): Promise<void> {
  scheduled = undefined;
  const url = new URL(location.href);
  const adapter = adapterFor(url);
  if (!adapter) return;
  const settings = await getSettings();
  if (!settings.enabled || !settings.providers[adapter.provider]) return;

  const snap = adapter.snapshot(document, url);
  reportSeen(adapter.provider, snap.turns.length, snap.streaming);
  linkPendingFiles(adapter.provider, snap.conversationId);
  const turns = tracker.next(snap, Date.now());
  if (turns.length === 0) return;
  const payload = buildPayload(snap, turns, location.href, browserName(), chrome.runtime.getManifest().version);
  if (!payload) return;
  try {
    const ack = (await chrome.runtime.sendMessage({ type: "capture", payload })) as { queued?: boolean } | undefined;
    if (ack?.queued) tracker.markSent(turns);
  } catch {
    // Background worker restarting; the turns stay unsent and are picked up on the next evaluation.
  }
}

// Files the owner attaches to the chat: read at the drop, file-picker or paste event (the page never gives them back),
// sent to the local receiver, and linked to the chat once the chat has its real id (a new chat has none at first).
const pendingFiles: { provider: Provider; sha256: string }[] = [];

function linkPendingFiles(provider: Provider, conversationId: string | null): void {
  if (pendingFiles.length === 0 || isTemporaryId(conversationId)) return;
  for (const f of pendingFiles.splice(0)) {
    if (f.provider !== provider) continue;
    chrome.runtime.sendMessage({ type: "file-link", provider, sha256: f.sha256, conversationId }).catch(() => undefined);
  }
}

async function onFiles(e: Event): Promise<void> {
  const files = filesFromEvent(e).filter(wanted); // read while the event is dispatched
  if (files.length === 0) return;
  const url = new URL(location.href);
  const adapter = adapterFor(url);
  if (!adapter) return;
  const settings = await getSettings();
  if (!settings.enabled || !settings.providers[adapter.provider] || settings.captureFiles === false) return;
  for (const f of files) {
    const buf = await f.arrayBuffer();
    const sha256 = await sha256Hex(buf);
    const conversationId = adapter.conversationId(new URL(location.href));
    try {
      await chrome.runtime.sendMessage({ type: "file", provider: adapter.provider, sha256, name: f.name, conversationId, data: toBase64(buf) });
      if (isTemporaryId(conversationId)) pendingFiles.push({ provider: adapter.provider, sha256 });
    } catch {
      // Background worker restarting: the owner can attach the file again, or use "mindora attach".
    }
  }
}
for (const t of ["drop", "change", "paste"]) document.addEventListener(t, (e) => void onFiles(e), true);

// Diagnostics for the options page: the page was seen and how many messages were found (counts only, no text).
let lastSeen = "";
let lastSeenAt = 0;
function reportSeen(provider: Provider, turns: number, streaming: boolean): void {
  const key = `${provider}:${turns}:${streaming}`;
  if (key === lastSeen && Date.now() - lastSeenAt < 15000) return;
  lastSeen = key;
  lastSeenAt = Date.now();
  // When nothing is found, include a structure-only outline (no text) so the layout change can be diagnosed.
  const outline = turns === 0 ? layoutOutline(document.querySelector("main") ?? document.body) : undefined;
  chrome.runtime.sendMessage({ type: "seen", provider, turns, streaming, outline }).catch(() => undefined);
}

function schedule(delay = 600): void {
  if (scheduled === undefined) scheduled = setTimeout(() => void evaluate(), delay);
}

new MutationObserver(() => {
  if (location.href !== lastUrl) lastUrl = location.href; // SPA navigation; tracker resets on conversation change
  schedule();
}).observe(document.documentElement, { childList: true, subtree: true, characterData: true });

// Settling is time-based, so re-check periodically even when the DOM is quiet.
setInterval(() => schedule(0), 1500);
schedule(1000);
