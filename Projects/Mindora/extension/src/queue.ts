import type { CapturePayload, CapturedTurn } from "./types";

/** Minimal async key-value storage (chrome.storage.local in the extension, an in-memory map in tests). */
export interface KV {
  get<T>(key: string): Promise<T | undefined>;
  set<T>(key: string, value: T): Promise<void>;
}

export interface QueueItem {
  key: string; // provider:conversationId
  payload: CapturePayload;
  attempts: number;
  nextAttemptAt: number;
  lastError?: string;
}

export interface DeadItem {
  key: string;
  turns: number;
  error: string;
  at: number;
}

export interface QueueStatus {
  pending: number;
  pendingTurns: number;
  dead: DeadItem[];
  lastSuccessAt?: number;
  lastError?: string;
  authProblem: boolean;
}

export type SendResult =
  | { ok: true }
  | { ok: false; status: number; error: string }; // status 0 = network failure / receiver not running

const QUEUE = "mindora.queue.v1";
const META = "mindora.queue.meta.v1";
const MAX_DEAD = 50;
const MAX_TURNS_PER_REQUEST = 200;

export function backoffMs(attempts: number, random = Math.random): number {
  const base = Math.min(30 * 60_000, 2_000 * 2 ** Math.min(attempts, 12));
  return Math.round(base * (0.75 + random() * 0.5));
}

/** Merges new turns into a queued payload; a re-captured turn replaces the earlier copy of the same index/role. */
export function mergeTurns(existing: CapturedTurn[], incoming: CapturedTurn[]): CapturedTurn[] {
  const map = new Map(existing.map((t) => [`${t.index}:${t.role}`, t] as const));
  for (const t of incoming) map.set(`${t.index}:${t.role}`, t);
  return [...map.values()].sort((a, b) => a.index - b.index || (a.role === "user" ? -1 : 1));
}

/**
 * Durable capture queue (SRS: captures survive browser restarts and receiver downtime). Items are stored per
 * conversation, so repeated captures of the same conversation coalesce instead of growing the queue.
 */
export class CaptureQueue {
  private chain: Promise<unknown> = Promise.resolve();

  constructor(private readonly kv: KV, private readonly now: () => number = Date.now) {}

  /** Serializes all queue mutations (content scripts can deliver captures concurrently). */
  private exclusive<T>(fn: () => Promise<T>): Promise<T> {
    const run = this.chain.then(fn, fn);
    this.chain = run.catch(() => undefined);
    return run;
  }

  private async items(): Promise<QueueItem[]> {
    return (await this.kv.get<QueueItem[]>(QUEUE)) ?? [];
  }

  private async meta(): Promise<Omit<QueueStatus, "pending" | "pendingTurns">> {
    return (await this.kv.get<Omit<QueueStatus, "pending" | "pendingTurns">>(META)) ?? { dead: [], authProblem: false };
  }

  enqueue(payload: CapturePayload): Promise<void> {
    return this.exclusive(async () => {
      const items = await this.items();
      const key = `${payload.provider}:${payload.conversationId}`;
      const found = items.find((i) => i.key === key);
      if (found) {
        found.payload = { ...payload, turns: mergeTurns(found.payload.turns, payload.turns) };
        found.nextAttemptAt = Math.min(found.nextAttemptAt, this.now());
      } else {
        items.push({ key, payload, attempts: 0, nextAttemptAt: this.now() });
      }
      await this.kv.set(QUEUE, items);
    });
  }

  /** Sends every item that is due. Returns the number of items delivered. */
  flush(send: (p: CapturePayload) => Promise<SendResult>): Promise<number> {
    return this.exclusive(async () => {
      const items = await this.items();
      const meta = await this.meta();
      const keep: QueueItem[] = [];
      let delivered = 0;
      let receiverDown = false;
      for (const item of items) {
        if (item.nextAttemptAt > this.now() || receiverDown) {
          keep.push(item);
          continue;
        }
        const result = await sendInBatches(item.payload, send);
        if (result.ok) {
          delivered++;
          meta.lastSuccessAt = this.now();
          meta.authProblem = false;
          continue;
        }
        if (result.status === 400 || result.status === 413 || result.status === 415 || result.status === 422) {
          // The receiver rejected the content itself: retrying cannot help. Keep a visible record.
          meta.dead = [{ key: item.key, turns: item.payload.turns.length, error: `${result.status}: ${result.error}`, at: this.now() }, ...meta.dead].slice(0, MAX_DEAD);
          meta.lastError = result.error;
          continue;
        }
        item.attempts++;
        item.lastError = result.status === 0 ? `receiver unreachable: ${result.error}` : `${result.status}: ${result.error}`;
        item.nextAttemptAt = this.now() + backoffMs(item.attempts);
        meta.lastError = item.lastError;
        if (result.status === 401 || result.status === 403) meta.authProblem = true;
        // When the receiver is down, the remaining items would fail the same way: stop for this round.
        if (result.status === 0) receiverDown = true;
        keep.push(item);
      }
      await this.kv.set(QUEUE, keep);
      await this.kv.set(META, meta);
      return delivered;
    });
  }

  async status(): Promise<QueueStatus> {
    const items = await this.items();
    const meta = await this.meta();
    return { ...meta, pending: items.length, pendingTurns: items.reduce((n, i) => n + i.payload.turns.length, 0) };
  }

  /** Makes every pending item due now (used by "Retry now" in the options page). */
  retryNow(): Promise<void> {
    return this.exclusive(async () => {
      const items = await this.items();
      for (const i of items) i.nextAttemptAt = this.now();
      await this.kv.set(QUEUE, items);
    });
  }
}

async function sendInBatches(payload: CapturePayload, send: (p: CapturePayload) => Promise<SendResult>): Promise<SendResult> {
  for (let i = 0; i < payload.turns.length; i += MAX_TURNS_PER_REQUEST) {
    const r = await send({ ...payload, turns: payload.turns.slice(i, i + MAX_TURNS_PER_REQUEST) });
    if (!r.ok) return r;
  }
  return { ok: true };
}

/** POSTs one payload to the local receiver. */
export async function postCapture(receiverUrl: string, token: string, payload: CapturePayload, fetchImpl: typeof fetch = fetch): Promise<SendResult> {
  if (!token) return { ok: false, status: 401, error: "no pairing token configured" };
  let url: URL;
  try {
    url = new URL("/v1/captures", receiverUrl);
  } catch {
    return { ok: false, status: 400, error: "invalid receiver URL" };
  }
  if (!isLoopback(url)) return { ok: false, status: 400, error: "receiver URL must be a loopback address" };
  try {
    const res = await fetchImpl(url.toString(), {
      method: "POST",
      headers: { "content-type": "application/json", authorization: `Bearer ${token}` },
      body: JSON.stringify(payload),
    });
    if (res.ok) return { ok: true };
    let error = res.statusText || "error";
    try {
      const body = (await res.json()) as { error?: string };
      if (body?.error) error = body.error;
    } catch {
      /* body was not JSON */
    }
    return { ok: false, status: res.status, error };
  } catch (e) {
    return { ok: false, status: 0, error: e instanceof Error ? e.message : String(e) };
  }
}

/** Captured text is only ever sent to this machine. */
export function isLoopback(u: URL): boolean {
  return (u.protocol === "http:" || u.protocol === "https:") && (u.hostname === "127.0.0.1" || u.hostname === "localhost" || u.hostname === "[::1]");
}
