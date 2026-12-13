import type { CapturePayload, CapturedTurn, PageSnapshot } from "./types";

/** Cheap stable hash (FNV-1a 32-bit) used to notice changed turn text. */
export function hash(s: string): string {
  let h = 0x811c9dc5;
  for (let i = 0; i < s.length; i++) {
    h ^= s.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return (h >>> 0).toString(16);
}

const turnKey = (t: CapturedTurn) => t.key ?? `${t.index}:${t.role}`;
const turnSig = (t: CapturedTurn) => hash(`${t.text}\u0000${t.attachments.map((a) => a.name).join("|")}`);

/**
 * Decides when visible turns are ready to send. A turn is sent only when it is complete: the provider is not
 * streaming and its text has not changed for `settleMs`. Unchanged turns are not re-sent; an edited or
 * regenerated turn is re-sent (the receiver keeps the earlier text as a revision).
 */
export class CompletionTracker {
  private readonly sent = new Map<string, string>();
  private lastSig = "";
  private stableSince = 0;
  private conversation: string | null = null;

  constructor(private readonly settleMs = 2500) {}

  /** Returns the turns to send now (possibly empty). */
  next(snap: PageSnapshot, now: number): CapturedTurn[] {
    if (snap.conversationId !== this.conversation) {
      this.conversation = snap.conversationId;
      this.sent.clear();
      this.lastSig = "";
      this.stableSince = now;
    }
    if (!snap.conversationId || snap.turns.length === 0) return [];

    const sig = hash(snap.turns.map(turnSig).join(",") + (snap.streaming ? "S" : ""));
    if (sig !== this.lastSig) {
      this.lastSig = sig;
      this.stableSince = now;
    }
    const settled = !snap.streaming && now - this.stableSince >= this.settleMs;

    const out: CapturedTurn[] = [];
    snap.turns.forEach((t, i) => {
      const isLast = i === snap.turns.length - 1;
      // Everything before the last turn is complete by construction; the last turn must settle first.
      const ready = t.complete && (!isLast || settled);
      if (!ready) return;
      const k = turnKey(t);
      const s = turnSig(t);
      if (this.sent.get(k) === s) return;
      out.push(t);
    });
    return out;
  }

  /** Marks turns as handed to the queue (the queue itself is durable). */
  markSent(turns: CapturedTurn[]): void {
    for (const t of turns) this.sent.set(turnKey(t), turnSig(t));
  }
}

export function buildPayload(snap: PageSnapshot, turns: CapturedTurn[], url: string, browser: string, version: string, now = new Date()): CapturePayload | null {
  if (!snap.conversationId || turns.length === 0) return null;
  // Never send query strings or fragments: they can carry tokens or tracking data.
  const u = new URL(url);
  const clean = `${u.origin}${u.pathname}`;
  return {
    schemaVersion: "1",
    provider: snap.provider,
    conversationId: snap.conversationId,
    url: clean,
    title: snap.title ?? undefined,
    ...(snap.order && snap.order.length > 0 ? { order: snap.order } : {}),
    browser,
    extensionVersion: version,
    turns: turns.map((t) => ({ ...t, capturedAt: t.capturedAt ?? now.toISOString() })),
  };
}
