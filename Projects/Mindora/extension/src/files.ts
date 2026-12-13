import type { KV, SendResult } from "./queue";
import { isLoopback } from "./queue";
import type { Provider } from "./types";

/*
 * Files the owner attaches to a chat. The chat page never gives a file back (it shows only a tile with the name), so
 * the content script reads the file at the moment the owner gives it to the page: a drop, the file picker, or a paste.
 * Only those files are read, nothing else on the computer, and they go only to the Mindora receiver on this computer.
 */

export const MAX_FILE_BYTES = 25 * 1024 * 1024;
const KINDS = /\.(pdf|docx?|xlsx?|xlsm|csv|pptx?|txt|md|json|rtf|odt|ods|png|jpe?g|webp)$/i;

export function wanted(f: { name: string; size: number }): boolean {
  return f.size > 0 && f.size <= MAX_FILE_BYTES && KINDS.test(f.name);
}

/** The files in a drop, a file-picker change or a paste. Must be called while the event is being dispatched. */
export function filesFromEvent(e: Event): File[] {
  if (e.type === "drop") return Array.from((e as DragEvent).dataTransfer?.files ?? []);
  if (e.type === "paste") return Array.from((e as ClipboardEvent).clipboardData?.files ?? []);
  if (e.type === "change") {
    const t = e.target as HTMLInputElement | null;
    if (t && t.tagName === "INPUT" && t.type === "file") return Array.from(t.files ?? []);
  }
  return [];
}

/** A provider's temporary id for a chat that has no id yet (ChatGPT "local-chatgpt:..."): never used to file a file. */
export function isTemporaryId(id: string | null | undefined): boolean {
  return !id || id.startsWith("local-");
}

export async function sha256Hex(buf: ArrayBuffer): Promise<string> {
  const d = new Uint8Array(await crypto.subtle.digest("SHA-256", buf));
  return Array.from(d, (b) => b.toString(16).padStart(2, "0")).join("");
}

export function toBase64(buf: ArrayBuffer): string {
  const bytes = new Uint8Array(buf);
  let s = "";
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(s);
}

export function fromBase64(s: string): Uint8Array {
  const bin = atob(s);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

export interface FileItem {
  provider: Provider;
  sha256: string;
  name: string;
  conversationId?: string;
  data?: string; // base64, dropped once the receiver has the file
  delivered: boolean;
  attempts: number;
  nextAttemptAt: number;
  createdAt: number;
  lastError?: string;
}

const KEY = "mindora.files.v1";
const WAIT_FOR_CHAT_MS = 24 * 3600_000;

/**
 * Durable queue of attached files (survives a browser restart and a stopped receiver). A file is sent once; when the
 * chat had no id yet, its id is sent later ("link"). An item ends when the receiver has the file and its chat.
 */
export class FileQueue {
  private chain: Promise<unknown> = Promise.resolve();
  constructor(private readonly kv: KV, private readonly now: () => number = Date.now) {}

  private exclusive<T>(fn: () => Promise<T>): Promise<T> {
    const run = this.chain.then(fn, fn);
    this.chain = run.catch(() => undefined);
    return run;
  }

  private async items(): Promise<FileItem[]> {
    return (await this.kv.get<FileItem[]>(KEY)) ?? [];
  }

  add(f: { provider: Provider; sha256: string; name: string; conversationId?: string | null; data: string }): Promise<void> {
    return this.exclusive(async () => {
      const items = await this.items();
      const conversationId = isTemporaryId(f.conversationId) ? undefined : f.conversationId!;
      const found = items.find((i) => i.provider === f.provider && i.sha256 === f.sha256);
      if (found) {
        if (!found.conversationId && conversationId) found.conversationId = conversationId;
        found.nextAttemptAt = this.now();
      } else items.push({ provider: f.provider, sha256: f.sha256, name: f.name, conversationId, data: f.data, delivered: false, attempts: 0, nextAttemptAt: this.now(), createdAt: this.now() });
      await this.kv.set(KEY, items);
    });
  }

  link(provider: Provider, sha256: string, conversationId: string): Promise<void> {
    return this.exclusive(async () => {
      if (isTemporaryId(conversationId)) return;
      const items = await this.items();
      const found = items.find((i) => i.provider === provider && i.sha256 === sha256);
      if (!found || found.conversationId) return;
      found.conversationId = conversationId;
      found.nextAttemptAt = this.now();
      await this.kv.set(KEY, items);
    });
  }

  flush(send: (i: FileItem) => Promise<SendResult>): Promise<number> {
    return this.exclusive(async () => {
      const keep: FileItem[] = [];
      let done = 0;
      for (const item of await this.items()) {
        const waiting = item.delivered && !item.conversationId;
        if (waiting) {
          if (this.now() - item.createdAt < WAIT_FOR_CHAT_MS) keep.push(item); // the receiver keeps the file meanwhile
          continue;
        }
        if (item.nextAttemptAt > this.now()) { keep.push(item); continue; }
        const r = await send(item);
        if (r.ok) {
          item.delivered = true;
          item.data = undefined;
          if (item.conversationId) done++;
          else keep.push(item);
          continue;
        }
        if (r.status === 404 && !item.data) continue; // the receiver lost the file and we no longer have it
        if (r.status === 413 || r.status === 422 || r.status === 400) continue; // rejected: retrying cannot help
        item.attempts++;
        item.lastError = `${r.status}: ${r.error}`;
        item.nextAttemptAt = this.now() + Math.min(30 * 60_000, 2_000 * 2 ** Math.min(item.attempts, 12));
        keep.push(item);
      }
      await this.kv.set(KEY, keep);
      return done;
    });
  }

  async pending(): Promise<number> {
    return (await this.items()).length;
  }
}

/** Sends one file (or, when it was already delivered, the link to its chat) to the local receiver. */
export async function postFile(receiverUrl: string, token: string, item: FileItem, fetchImpl: typeof fetch = fetch): Promise<SendResult> {
  if (!token) return { ok: false, status: 401, error: "no pairing token configured" };
  let url: URL;
  try {
    url = new URL("/v1/attachments", receiverUrl);
  } catch {
    return { ok: false, status: 400, error: "invalid receiver URL" };
  }
  if (!isLoopback(url)) return { ok: false, status: 400, error: "receiver URL must be a loopback address" };
  const headers: Record<string, string> = {
    "content-type": "application/octet-stream",
    authorization: `Bearer ${token}`,
    "x-mindora-provider": item.provider,
    "x-mindora-sha256": item.sha256,
    "x-mindora-name": encodeURIComponent(item.name),
  };
  if (item.conversationId) headers["x-mindora-conversation"] = item.conversationId;
  try {
    const body = item.delivered || !item.data ? new Uint8Array(0) : fromBase64(item.data);
    const res = await fetchImpl(url.toString(), { method: "POST", headers, body: body as unknown as BodyInit });
    if (res.ok) return { ok: true };
    let error = res.statusText || "error";
    try {
      const b = (await res.json()) as { error?: string };
      if (b?.error) error = b.error;
    } catch {
      /* not JSON */
    }
    return { ok: false, status: res.status, error };
  } catch (e) {
    return { ok: false, status: 0, error: e instanceof Error ? e.message : String(e) };
  }
}
