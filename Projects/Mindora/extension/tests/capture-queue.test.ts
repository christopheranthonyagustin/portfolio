import { buildPayload, CompletionTracker } from "../src/capture";
import { backoffMs, CaptureQueue, isLoopback, mergeTurns, postCapture, type KV, type SendResult } from "../src/queue";
import type { CapturePayload, CapturedTurn, PageSnapshot } from "../src/types";

const t = (index: number, role: "user" | "assistant", text: string, complete = true): CapturedTurn => ({
  index, role, text, complete, codeBlocks: [], tables: [], links: [], attachments: [],
});

const snap = (turns: CapturedTurn[], streaming = false, id: string | null = "c1"): PageSnapshot => ({
  provider: "chatgpt", conversationId: id, title: "T", turns, streaming,
});

class MemKV implements KV {
  data = new Map<string, unknown>();
  async get<T>(k: string) { return structuredClone(this.data.get(k)) as T | undefined; }
  async set<T>(k: string, v: T) { this.data.set(k, structuredClone(v)); }
}

const payload = (turns: CapturedTurn[], id = "c1"): CapturePayload => ({
  schemaVersion: "1", provider: "chatgpt", conversationId: id, url: "https://chatgpt.com/c/" + id, turns,
});

describe("completion detection", () => {
  it("waits for streaming to stop and the last turn to settle", () => {
    const tr = new CompletionTracker(2000);
    const q = t(0, "user", "question");
    expect(tr.next(snap([q, t(1, "assistant", "partial", false)], true), 0).map((x) => x.index)).toEqual([0]);
    tr.markSent([q]);
    // Streaming finished but the text just changed: not settled yet.
    expect(tr.next(snap([q, t(1, "assistant", "full answer")]), 1000)).toEqual([]);
    expect(tr.next(snap([q, t(1, "assistant", "full answer")]), 2500)).toEqual([]);
    const ready = tr.next(snap([q, t(1, "assistant", "full answer")]), 3100);
    expect(ready.map((x) => x.text)).toEqual(["full answer"]);
  });

  it("does not resend unchanged turns but resends a regenerated answer", () => {
    const tr = new CompletionTracker(0);
    const turns = [t(0, "user", "q"), t(1, "assistant", "a1")];
    tr.next(snap(turns), 0);
    const first = tr.next(snap(turns), 10);
    expect(first).toHaveLength(2);
    tr.markSent(first);
    expect(tr.next(snap(turns), 20)).toEqual([]);
    const regenerated = [t(0, "user", "q"), t(1, "assistant", "a2")];
    tr.next(snap(regenerated), 30);
    expect(tr.next(snap(regenerated), 40).map((x) => x.text)).toEqual(["a2"]);
  });

  it("resets on navigation to another conversation and ignores pages without an id", () => {
    const tr = new CompletionTracker(0);
    const turns = [t(0, "user", "q"), t(1, "assistant", "a")];
    tr.next(snap(turns), 0);
    tr.markSent(tr.next(snap(turns), 1));
    tr.next(snap(turns, false, "c2"), 2);
    expect(tr.next(snap(turns, false, "c2"), 3)).toHaveLength(2);
    expect(tr.next(snap(turns, false, null), 4)).toEqual([]);
  });

  it("builds payloads without query strings or fragments", () => {
    const p = buildPayload(snap([t(0, "user", "q")]), [t(0, "user", "q")], "https://chatgpt.com/c/c1?token=secret#x", "chrome", "1.0.0", new Date("2026-12-01T00:00:00Z"))!;
    expect(p.url).toBe("https://chatgpt.com/c/c1");
    expect(p.turns[0].capturedAt).toBe("2026-12-01T00:00:00.000Z");
    expect(buildPayload(snap([], false, null), [], "https://chatgpt.com/", "chrome", "1")).toBeNull();
  });
});

describe("durable queue", () => {
  it("coalesces captures of the same conversation and replaces re-captured turns", async () => {
    const kv = new MemKV();
    const q = new CaptureQueue(kv, () => 0);
    await q.enqueue(payload([t(0, "user", "q"), t(1, "assistant", "old")]));
    await q.enqueue(payload([t(1, "assistant", "new"), t(2, "user", "next")]));
    const st = await q.status();
    expect(st.pending).toBe(1);
    expect(st.pendingTurns).toBe(3);
    const sent: CapturePayload[] = [];
    await q.flush(async (p) => { sent.push(p); return { ok: true }; });
    expect(sent[0].turns.map((x) => x.text)).toEqual(["q", "new", "next"]);
    expect((await q.status()).pending).toBe(0);
  });

  it("survives a restart (state lives in storage) and retries with backoff while the receiver is down", async () => {
    const kv = new MemKV();
    let now = 0;
    await new CaptureQueue(kv, () => now).enqueue(payload([t(0, "user", "q")]));
    const down = async (): Promise<SendResult> => ({ ok: false, status: 0, error: "Failed to fetch" });
    const q2 = new CaptureQueue(kv, () => now); // new worker instance, same storage
    expect(await q2.flush(down)).toBe(0);
    const st = await q2.status();
    expect(st.pending).toBe(1);
    expect(st.lastError).toContain("unreachable");
    let calls = 0;
    const up = async (): Promise<SendResult> => { calls++; return { ok: true }; };
    expect(await q2.flush(up)).toBe(0); // still backing off
    expect(calls).toBe(0);
    now = 60 * 60_000;
    expect(await q2.flush(up)).toBe(1);
    expect((await q2.status()).lastSuccessAt).toBe(now);
  });

  it("stops the round at the first unreachable error instead of hammering the receiver", async () => {
    const q = new CaptureQueue(new MemKV(), () => 0);
    await q.enqueue(payload([t(0, "user", "a")], "c1"));
    await q.enqueue(payload([t(0, "user", "b")], "c2"));
    let calls = 0;
    await q.flush(async () => { calls++; return { ok: false, status: 0, error: "down" }; });
    expect(calls).toBe(1);
  });

  it("moves payloads the receiver rejects to a visible dead-letter list", async () => {
    const q = new CaptureQueue(new MemKV(), () => 5);
    await q.enqueue(payload([t(0, "user", "q")]));
    await q.flush(async () => ({ ok: false, status: 422, error: "Invalid role" }));
    const st = await q.status();
    expect(st.pending).toBe(0);
    expect(st.dead[0]).toMatchObject({ key: "chatgpt:c1", error: "422: Invalid role" });
  });

  it("flags authentication problems and keeps the capture", async () => {
    const q = new CaptureQueue(new MemKV(), () => 0);
    await q.enqueue(payload([t(0, "user", "q")]));
    await q.flush(async () => ({ ok: false, status: 401, error: "unauthorized" }));
    const st = await q.status();
    expect(st.authProblem).toBe(true);
    expect(st.pending).toBe(1);
  });

  it("splits very long conversations into several requests", async () => {
    const q = new CaptureQueue(new MemKV(), () => 0);
    await q.enqueue(payload(Array.from({ length: 450 }, (_, i) => t(i, i % 2 ? "assistant" : "user", "x" + i))));
    const sizes: number[] = [];
    await q.flush(async (p) => { sizes.push(p.turns.length); return { ok: true }; });
    expect(sizes).toEqual([200, 200, 50]);
  });

  it("serializes concurrent enqueues without losing turns", async () => {
    const q = new CaptureQueue(new MemKV(), () => 0);
    await Promise.all(Array.from({ length: 20 }, (_, i) => q.enqueue(payload([t(i, "user", "m" + i)]))));
    expect((await q.status()).pendingTurns).toBe(20);
  });

  it("backoff grows, is capped and jittered", () => {
    expect(backoffMs(1, () => 0.5)).toBe(4000);
    expect(backoffMs(3, () => 0.5)).toBe(16000);
    expect(backoffMs(50, () => 0.5)).toBe(30 * 60_000);
    expect(backoffMs(2, () => 0)).toBeLessThan(backoffMs(2, () => 1));
  });

  it("merges by index and role in conversation order", () => {
    const m = mergeTurns([t(1, "assistant", "a"), t(0, "user", "q")], [t(0, "user", "q2")]);
    expect(m.map((x) => x.text)).toEqual(["q2", "a"]);
  });
});

describe("receiver client", () => {
  it("only talks to loopback addresses", () => {
    expect(isLoopback(new URL("http://127.0.0.1:47821"))).toBe(true);
    expect(isLoopback(new URL("http://localhost:47821"))).toBe(true);
    expect(isLoopback(new URL("http://192.168.1.10:47821"))).toBe(false);
    expect(isLoopback(new URL("https://example.com"))).toBe(false);
  });

  it("refuses to send anywhere else or without a token", async () => {
    const f = vi.fn();
    expect(await postCapture("http://10.0.0.1:47821", "tok", payload([]), f)).toMatchObject({ ok: false, status: 400 });
    expect(await postCapture("http://127.0.0.1:47821", "", payload([]), f)).toMatchObject({ ok: false, status: 401 });
    expect(f).not.toHaveBeenCalled();
  });

  it("sends JSON with the bearer token and reports receiver errors", async () => {
    const f = vi.fn(async () => new Response(JSON.stringify({ error: "payload too large" }), { status: 413 }));
    const r = await postCapture("http://127.0.0.1:47821", "tok", payload([t(0, "user", "q")]), f as unknown as typeof fetch);
    expect(r).toEqual({ ok: false, status: 413, error: "payload too large" });
    const [url, init] = f.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe("http://127.0.0.1:47821/v1/captures");
    expect((init.headers as Record<string, string>).authorization).toBe("Bearer tok");
    const failing = vi.fn(async () => { throw new TypeError("Failed to fetch"); });
    expect(await postCapture("http://127.0.0.1:47821", "tok", payload([]), failing as unknown as typeof fetch)).toMatchObject({ ok: false, status: 0 });
  });
});
