import { readFileSync } from "node:fs";
import { join } from "node:path";
import { chatgpt, chatgptId, claude, gemini } from "../src/adapters";
import { CompletionTracker } from "../src/capture";
import { stripUiLines } from "../src/dom";

function load(name: string): Document {
  return new DOMParser().parseFromString(readFileSync(join(__dirname, "fixtures", name), "utf8"), "text/html");
}

describe("F3: ChatGPT conversation ids with a colon", () => {
  it("keeps the whole id of local chats, decoded from the address", () => {
    const enc = "https://chatgpt.com/c/local-chatgpt%3A93756d5b-ec75-4053-9d10-d45e81c567a0";
    expect(chatgpt.conversationId(new URL(enc))).toBe("local-chatgpt:93756d5b-ec75-4053-9d10-d45e81c567a0");
    expect(chatgpt.conversationId(new URL("https://chatgpt.com/c/local-chatgpt:841f5eb6-5b4e-4139-9053-4221b47c0ef5"))).toBe(
      "local-chatgpt:841f5eb6-5b4e-4139-9053-4221b47c0ef5",
    );
  });

  it("gives two local chats two different ids (they were merged into 'local-chatgpt')", () => {
    const a = chatgpt.conversationId(new URL("https://chatgpt.com/c/local-chatgpt%3Aaaaa-1"));
    const b = chatgpt.conversationId(new URL("https://chatgpt.com/c/local-chatgpt%3Abbbb-2"));
    expect(a).not.toBe(b);
    expect(a).not.toBe("local-chatgpt");
  });

  it("still reads ordinary, signed-out and custom-GPT ids, and rejects unsafe ones", () => {
    expect(chatgptId("/c/6b13f23d-70ac-83ec-8ce4-47b3c7a00d57")).toBe("6b13f23d-70ac-83ec-8ce4-47b3c7a00d57");
    expect(chatgptId("/uc/abc-1")).toBe("abc-1");
    expect(chatgptId("/g/g-xyz-mygpt/c/abc-2")).toBe("abc-2");
    expect(chatgptId("/c/abc%20def")).toBeNull();
    expect(chatgptId("/c/%E0%A4%A")).toBeNull();
    expect(chatgptId("/")).toBeNull();
  });

  it("captures turns of a local chat page under its full id", () => {
    const snap = chatgpt.snapshot(load("chatgpt-2026.html"), new URL("https://chatgpt.com/c/local-chatgpt%3A93756d5b"));
    expect(snap.conversationId).toBe("local-chatgpt:93756d5b");
    expect(snap.turns.length).toBe(2);
  });
});

describe("F4: Claude adapter, 2026 markup (synthetic fixture)", () => {
  const url = new URL("https://claude.ai/chat/bb1455f9-2e34-424d-8b46-3475f96ec2d3");
  const snap = claude.snapshot(load("claude-2026.html"), url);

  it("matches chat and project chat addresses", () => {
    expect(claude.conversationId(url)).toBe("bb1455f9-2e34-424d-8b46-3475f96ec2d3");
    expect(claude.conversationId(new URL("https://claude.ai/project/0199-p/chat/abc-123"))).toBe("abc-123");
    expect(claude.conversationId(new URL("https://claude.ai/new"))).toBeNull();
    expect(claude.conversationId(new URL("https://claude.ai/project/0199-p"))).toBeNull();
  });

  it("reads user and assistant turns in order, the last one incomplete while streaming", () => {
    expect(snap.title).toBe("Name question");
    expect(snap.turns.map((t) => `${t.index}/${t.role}`)).toEqual(["0/user", "1/assistant", "2/user", "3/assistant"]);
    expect(snap.turns[0].text).toBe("what is my name?");
    expect(snap.turns[1].complete).toBe(true);
    expect(snap.turns[3].complete).toBe(false);
    expect(snap.streaming).toBe(true);
  });

  it("keeps only the answer: no tool rows, timestamps, buttons or artifact chrome", () => {
    const a = snap.turns[1].text;
    expect(a).toContain("You haven’t told me your name yet. What should I call you?");
    expect(a).toContain("Tell me and I will remember it.");
    for (const junk of ["Read memory", "Mindora, Work AI Toolkit", "Checking whether", "minutes ago", "Copy", "Retry", "Edit", "Version 2", "Click to open"])
      expect(a + snap.turns[0].text).not.toContain(junk);
  });

  it("gives the same text when only the relative timestamp changes (no new version)", () => {
    const doc = load("claude-2026.html");
    doc.querySelectorAll("[data-state=delayed-open] span, .text-xs").forEach((n) => (n.textContent = "43 minutes ago43 minutes ago"));
    const later = claude.snapshot(doc, url);
    expect(later.turns[1].text).toBe(snap.turns[1].text);
    const tracker = new CompletionTracker(0);
    const done = { ...snap, streaming: false, turns: snap.turns.slice(0, 2) };
    tracker.markSent(tracker.next(done, 0));
    expect(tracker.next({ ...later, streaming: false, turns: later.turns.slice(0, 2) }, 10)).toEqual([]);
  });

  it("lists attachments, images, links, videos and artifacts as references", () => {
    expect(snap.turns[0].attachments.map((x) => x.name)).toEqual(["profile.pdf"]);
    const um = snap.turns[0].media!;
    expect(um.find((m) => m.type === "file")?.name).toBe("profile.pdf");
    expect(um.find((m) => m.type === "image")).toEqual({ type: "image", name: "whiteboard.png", url: "https://claude.ai/api/org/files/abc/preview" });
    const am = snap.turns[1].media!;
    expect(am).toContainEqual({ type: "youtube", name: "this video", url: "https://www.youtube.com/watch?v=abc123" });
    expect(am).toContainEqual({ type: "link", name: "the guide", url: "https://example.org/guide" });
    const art = am.find((m) => m.name.startsWith("Artifact:"));
    expect(art?.name).toBe("Artifact: Name form");
    expect(art?.url).toBeNull();
    expect(art?.note).toContain("not captured");
  });
});

describe("Gemini adapter with media (synthetic fixture)", () => {
  const snap = gemini.snapshot(load("gemini-media.html"), new URL("https://gemini.google.com/app/f00ba4"));

  it("reads the turns", () => {
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant"]);
    expect(snap.turns[0].text).toBe("What should I plant here?");
    expect(snap.turns[1].text).toContain("Tomatoes suit this soil.");
  });

  it("records uploads, images and YouTube links; never claims a blob image was captured; skips icons", () => {
    const um = snap.turns[0].media!;
    expect(um).toContainEqual({ type: "file", name: "soil-test.pdf", url: null });
    const blob = um.find((m) => m.type === "image")!;
    expect(blob.url).toBeNull();
    expect(blob.note).toContain("not captured");
    const am = snap.turns[1].media!;
    expect(am).toContainEqual({ type: "image", name: "Tomato bed diagram", url: "https://lh3.googleusercontent.com/abc=w600" });
    expect(am.filter((m) => m.type === "youtube").map((m) => m.url)).toEqual(["https://youtu.be/xyz789", "https://www.youtube.com/embed/xyz789"]);
    expect(am.some((m) => (m.url ?? "").includes("favicon"))).toBe(false);
  });
});

describe("ChatGPT media (synthetic fixture)", () => {
  it("records links of an answer as media without the provider's own navigation", () => {
    const snap = chatgpt.snapshot(load("chatgpt-2026.html"), new URL("https://chatgpt.com/c/abc"));
    expect(snap.turns[1].media).toContainEqual({ type: "link", name: "SQLite website", url: "https://sqlite.org/" });
  });
});

describe("interface text", () => {
  it("drops relative timestamps and button labels at the edges only", () => {
    expect(stripUiLines("Answer.\n\njust nowjust now")).toBe("Answer.");
    expect(stripUiLines("Answer.\n12 minutes ago12 minutes ago\nCopy\nRetry")).toBe("Answer.");
    expect(stripUiLines("Copy\nthis line stays\nCopy\nthis too")).toBe("this line stays\nCopy\nthis too");
    expect(stripUiLines("I left 2 minutes ago.")).toBe("I left 2 minutes ago.");
  });
});

describe("signed-in ChatGPT: virtualized turns are identified by key, never by page order", () => {
  const url = new URL("https://chatgpt.com/c/abc-signed-in-1");

  it("gives each message the exchange key and reports the visible order", () => {
    const snap = chatgpt.snapshot(load("chatgpt-signedin-2026.html"), url);
    expect(snap.turns.map((t) => t.key)).toEqual(["k1:user", "k1:assistant", "k2:user", "k2:assistant"]);
    expect(snap.order).toEqual(["k1:user", "k1:assistant", "k2:user", "k2:assistant"]);
  });

  it("skips an exchange with neither a turn number nor a key instead of guessing its position", () => {
    const doc = load("chatgpt-signedin-2026.html");
    doc.querySelectorAll("[data-turn-key], [data-content-search-turn-key], [data-chatgpt-selection-message-id], [data-dil-source-message-id], [data-dil-message-id]")
      .forEach((n) => ["data-turn-key", "data-chatgpt-selection-message-id", "data-dil-source-message-id"].forEach((a) => n.removeAttribute(a)));
    const snap = chatgpt.snapshot(doc, url);
    expect(snap.turns).toEqual([]);
  });

  it("does not re-send a message when scrolling shifts its page position", () => {
    const tracker = new CompletionTracker(0);
    const first = chatgpt.snapshot(load("chatgpt-signedin-2026.html"), url);
    tracker.markSent(tracker.next(first, 0));
    // Scrolled: the first exchange left the page, so the second is now first in page order.
    const doc = load("chatgpt-signedin-2026.html");
    doc.querySelector("[data-virtualized-turn]")!.remove();
    const scrolled = chatgpt.snapshot(doc, url);
    expect(scrolled.turns[0].key).toBe("k2:user");
    expect(tracker.next(scrolled, 10)).toEqual([]);
  });

  it("puts the visible order in the payload", async () => {
    const { buildPayload } = await import("../src/capture");
    const snap = chatgpt.snapshot(load("chatgpt-signedin-2026.html"), url);
    const p = buildPayload(snap, snap.turns.slice(2), url.href, "test", "1.1.1")!;
    expect(p.order).toEqual(["k1:user", "k1:assistant", "k2:user", "k2:assistant"]);
    expect(p.turns.map((t) => t.key)).toEqual(["k2:user", "k2:assistant"]);
  });
});
