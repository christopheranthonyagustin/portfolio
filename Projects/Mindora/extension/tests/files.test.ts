import { FileQueue, filesFromEvent, fromBase64, isTemporaryId, postFile, sha256Hex, toBase64, wanted, type FileItem } from "../src/files";
import type { KV } from "../src/queue";

function memKV(): KV {
  const m = new Map<string, unknown>();
  return { get: async <T,>(k: string) => m.get(k) as T | undefined, set: async <T,>(k: string, v: T) => void m.set(k, v) };
}

describe("attached files", () => {
  it("reads the files of a drop, a file picker and a paste, and only document-like files of at most 25 MB", () => {
    const pdf = new File([new Uint8Array([37, 80, 68, 70])], "TEST offer.pdf", { type: "application/pdf" });
    const drop = new Event("drop") as DragEvent;
    Object.defineProperty(drop, "dataTransfer", { value: { files: [pdf] } });
    expect(filesFromEvent(drop).map((f) => f.name)).toEqual(["TEST offer.pdf"]);

    const input = document.createElement("input");
    input.type = "file";
    Object.defineProperty(input, "files", { value: [pdf] });
    const change = new Event("change");
    Object.defineProperty(change, "target", { value: input });
    expect(filesFromEvent(change)).toHaveLength(1);

    const text = document.createElement("input");
    const other = new Event("change");
    Object.defineProperty(other, "target", { value: text });
    expect(filesFromEvent(other)).toHaveLength(0);

    expect(wanted({ name: "a.pdf", size: 10 })).toBe(true);
    expect(wanted({ name: "a.exe", size: 10 })).toBe(false);
    expect(wanted({ name: "a.pdf", size: 26 * 1024 * 1024 })).toBe(false);
    expect(isTemporaryId("local-chatgpt:42e4")).toBe(true);
    expect(isTemporaryId("6b16528f-d1dc")).toBe(false);
  });

  it("hashes and encodes the bytes without changing them", async () => {
    const bytes = new TextEncoder().encode("abc");
    expect(await sha256Hex(bytes.buffer as ArrayBuffer)).toBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    expect(Array.from(fromBase64(toBase64(bytes.buffer as ArrayBuffer)))).toEqual([97, 98, 99]);
  });

  it("sends a file attached before the chat had an id, then links it once the real id is known", async () => {
    let now = 1000;
    const q = new FileQueue(memKV(), () => now);
    const sent: { delivered: boolean; conversationId?: string; hasData: boolean }[] = [];
    const send = async (i: FileItem) => {
      sent.push({ delivered: i.delivered, conversationId: i.conversationId, hasData: !!i.data });
      return { ok: true as const };
    };
    await q.add({ provider: "chatgpt", sha256: "a".repeat(64), name: "TEST offer.pdf", conversationId: "local-chatgpt:1", data: "JVBERg==" });
    expect(await q.flush(send)).toBe(0); // the file is delivered, the chat is not known yet
    expect(sent[0]).toEqual({ delivered: false, conversationId: undefined, hasData: true });
    expect(await q.pending()).toBe(1);

    await q.link("chatgpt", "a".repeat(64), "local-chatgpt:1"); // a temporary id is never used
    await q.flush(send);
    expect(sent).toHaveLength(1);

    await q.link("chatgpt", "a".repeat(64), "6b16528f-d1dc");
    now += 10;
    expect(await q.flush(send)).toBe(1);
    expect(sent[1]).toEqual({ delivered: true, conversationId: "6b16528f-d1dc", hasData: false }); // link only, no bytes again
    expect(await q.pending()).toBe(0);
  });

  it("keeps a file while the receiver is down and drops one the receiver rejects", async () => {
    let now = 0;
    const q = new FileQueue(memKV(), () => now);
    await q.add({ provider: "chatgpt", sha256: "b".repeat(64), name: "x.pdf", conversationId: "c1", data: "AA==" });
    await q.flush(async () => ({ ok: false, status: 0, error: "down" }));
    expect(await q.pending()).toBe(1);
    now += 60 * 60_000;
    await q.flush(async () => ({ ok: false, status: 422, error: "bad" }));
    expect(await q.pending()).toBe(0);
  });

  it("posts the bytes with the chat in headers, and only to this computer", async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const fake = (async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return new Response("{}", { status: 200 });
    }) as unknown as typeof fetch;
    const item: FileItem = { provider: "chatgpt", sha256: "c".repeat(64), name: "Job Offer (2).pdf", conversationId: "c9", data: "JVBERg==", delivered: false, attempts: 0, nextAttemptAt: 0, createdAt: 0 };
    expect(await postFile("http://127.0.0.1:47821", "tok", item, fake)).toEqual({ ok: true });
    const h = calls[0].init.headers as Record<string, string>;
    expect(calls[0].url).toBe("http://127.0.0.1:47821/v1/attachments");
    expect(h["x-mindora-name"]).toBe("Job%20Offer%20(2).pdf");
    expect(h["x-mindora-conversation"]).toBe("c9");
    expect((await postFile("https://example.com", "tok", item, fake)).ok).toBe(false);
  });
});
