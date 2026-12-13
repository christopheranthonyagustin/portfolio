import { readFileSync } from "node:fs";
import { join } from "node:path";
import { adapterFor, chatgpt, claude, gemini } from "../src/adapters";

function load(name: string): Document {
  const html = readFileSync(join(__dirname, "fixtures", name), "utf8");
  return new DOMParser().parseFromString(html, "text/html");
}

describe("adapter selection", () => {
  it("matches only the supported providers", () => {
    expect(adapterFor(new URL("https://chatgpt.com/c/abc"))?.provider).toBe("chatgpt");
    expect(adapterFor(new URL("https://chat.openai.com/c/abc"))?.provider).toBe("chatgpt");
    expect(adapterFor(new URL("https://claude.ai/chat/1"))?.provider).toBe("claude");
    expect(adapterFor(new URL("https://gemini.google.com/app/1"))?.provider).toBe("gemini");
    expect(adapterFor(new URL("https://evil.example/chatgpt.com"))).toBeNull();
    expect(adapterFor(new URL("https://chatgpt.com.evil.example/c/1"))).toBeNull();
  });

  it("extracts conversation ids and rejects unsafe ones", () => {
    expect(chatgpt.conversationId(new URL("https://chatgpt.com/c/68a1-b2c3"))).toBe("68a1-b2c3");
    expect(chatgpt.conversationId(new URL("https://chatgpt.com/"))).toBeNull();
    expect(claude.conversationId(new URL("https://claude.ai/chat/0b1c2d3e-aaaa"))).toBe("0b1c2d3e-aaaa");
    expect(gemini.conversationId(new URL("https://gemini.google.com/app/f00ba4"))).toBe("f00ba4");
  });
});

describe("ChatGPT adapter (synthetic fixture)", () => {
  const url = new URL("https://chatgpt.com/c/conv-1?model=x#frag");
  const snap = chatgpt.snapshot(load("chatgpt.html"), url);

  it("reads user and assistant turns in order", () => {
    expect(snap.conversationId).toBe("conv-1");
    expect(snap.title).toBe("Hybrid search basics");
    expect(snap.streaming).toBe(false);
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant"]);
    expect(snap.turns[0].text).toBe("Explain how BM25 and dense retrieval are combined.");
    expect(snap.turns[0].attachments).toEqual([{ name: "notes.pdf", kind: "pdf", url: null }]);
  });

  it("keeps structure: headings, lists, code with language, tables and safe links", () => {
    const a = snap.turns[1];
    expect(a.text).toContain("### Reciprocal rank fusion");
    expect(a.text).toContain("1. Run BM25.");
    expect(a.text).toContain("```python\ndef rrf(ranks, k=60):");
    expect(a.codeBlocks).toEqual([{ language: "python", code: "def rrf(ranks, k=60):\n    return sum(1 / (k + r) for r in ranks)" }]);
    expect(a.tables[0]).toBe("| Method | Strength |\n| --- | --- |\n| BM25 | Exact terms |\n| Dense | Meaning |");
    expect(a.links).toEqual([{ text: "the paper", href: "https://example.org/rrf" }]);
    expect(a.text).not.toContain("javascript:");
    expect(a.text).not.toContain("Copy code");
    expect(a.text).not.toMatch(/^python$/m);
  });

  it("marks the last assistant turn incomplete while streaming", () => {
    const doc = load("chatgpt.html");
    doc.body.insertAdjacentHTML("beforeend", '<button data-testid="stop-button">Stop</button>');
    const s = chatgpt.snapshot(doc, url);
    expect(s.streaming).toBe(true);
    expect(s.turns[1].complete).toBe(false);
    expect(s.turns[0].complete).toBe(true);
  });
});

describe("ChatGPT adapter, 2026-12 markup (synthetic fixture)", () => {
  const signedOut = new URL("https://chatgpt.com/uc/6b147d7f-cf88-83ea-afb2-71f37955aaf8");
  const snap = chatgpt.snapshot(load("chatgpt-2026.html"), signedOut);

  it("reads li[data-message-role] turns and the conversation id from /uc/ URLs", () => {
    expect(snap.conversationId).toBe("6b147d7f-cf88-83ea-afb2-71f37955aaf8");
    expect(snap.title).toBe("SQLite journal modes");
    expect(snap.streaming).toBe(false);
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant"]);
    expect(snap.turns[0].text).toBe("Give a table of SQLite journal modes and a python line.");
  });

  it("keeps the table, code language and clean links, and drops buttons, ads and status text", () => {
    const a = snap.turns[1];
    expect(a.tables[0]).toBe("| Journal mode | Description |\n| --- | --- |\n| WAL | Write-ahead log |");
    expect(a.codeBlocks).toEqual([{ language: "python", code: 'print("hi")' }]);
    expect(a.text).toContain("```python\nprint(\"hi\")\n```");
    expect(a.links).toEqual([{ text: "SQLite website", href: "https://sqlite.org/" }]);
    for (const junk of ["Sponsored", "Copy", "Share", "Response complete", "ChatGPT said"]) expect(a.text).not.toContain(junk);
    expect(a.text).not.toMatch(/^python$/m);
  });

  it("falls back to the page's conversation id when the URL has none", () => {
    expect(chatgpt.snapshot(load("chatgpt-2026.html"), new URL("https://chatgpt.com/")).conversationId).toBe("6b147d7f-cf88-83ea-afb2-71f37955aaf8");
  });

  it("treats a busy answer as streaming", () => {
    const doc = load("chatgpt-2026.html");
    doc.querySelector('[aria-busy="false"]')!.setAttribute("aria-busy", "true");
    const s = chatgpt.snapshot(doc, signedOut);
    expect(s.streaming).toBe(true);
    expect(s.turns[1].complete).toBe(false);
  });
});

describe("Claude adapter (synthetic fixture)", () => {
  const snap = claude.snapshot(load("claude.html"), new URL("https://claude.ai/chat/abc-123"));

  it("reads turns, attachments and streaming state", () => {
    expect(snap.title).toBe("Queue design");
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant", "user", "assistant"]);
    expect(snap.turns[0].attachments[0].name).toBe("design.md");
    expect(snap.turns[0].text).toBe("Should the job queue use leases?");
    expect(snap.turns[1].codeBlocks[0].language).toBe("sql");
    expect(snap.turns[1].complete).toBe(true);
    expect(snap.turns[3].complete).toBe(false);
    expect(snap.streaming).toBe(true);
  });
});

describe("Gemini adapter: hidden speaker headings (synthetic fixture)", () => {
  const snap = gemini.snapshot(load("gemini-2026.html"), new URL("https://gemini.google.com/app/xyz"));

  it("drops the 'You said' / 'Gemini said' labels and keeps the message", () => {
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant", "user"]);
    expect(snap.turns[0].text).toBe("In SQLite, what does the WITHOUT ROWID table option change?");
    expect(snap.turns[1].text).toBe("It stores rows in a B-tree keyed by the primary key.");
    expect(snap.turns[2].text).toBe("Thanks");
    for (const t of snap.turns) expect(t.text).not.toMatch(/said|#####/);
  });
});

describe("Gemini adapter (synthetic fixture)", () => {
  const snap = gemini.snapshot(load("gemini.html"), new URL("https://gemini.google.com/app/xyz"));

  it("reads custom-element turns with nested lists and labelled code", () => {
    expect(snap.title).toBe("Backup strategy");
    expect(snap.turns.map((t) => t.role)).toEqual(["user", "assistant"]);
    expect(snap.turns[0].text).toBe("How often should I back up SQLite?");
    const a = snap.turns[1];
    expect(a.text).toContain("Back up *nightly*");
    expect(a.text).toContain("- Keep 14 copies");
    expect(a.text).toContain("  - check the SHA-256");
    expect(a.codeBlocks[0]).toEqual({ language: "bash", code: 'sqlite3 mindora.db ".backup backup.db"' });
    expect(a.text).not.toMatch(/^Bash$/m);
  });
});

describe("unknown markup", () => {
  it("captures nothing rather than guessing", () => {
    const doc = new DOMParser().parseFromString("<html><body><div class='chat'>hello</div></body></html>", "text/html");
    expect(chatgpt.snapshot(doc, new URL("https://chatgpt.com/c/1")).turns).toEqual([]);
    expect(claude.snapshot(doc, new URL("https://claude.ai/chat/1")).turns).toEqual([]);
    expect(gemini.snapshot(doc, new URL("https://gemini.google.com/app/1")).turns).toEqual([]);
  });
});

describe("layout outline (diagnostics)", () => {
  it("keeps structure and role words but never message text or ids", async () => {
    const { layoutOutline } = await import("../src/dom");
    const out = layoutOutline(load("chatgpt-2026.html").body);
    expect(out).toContain("li[data-message-role=user]");
    expect(out).toContain("[data-conversation-id]");
    expect(out).not.toContain("6b147d7f");
    expect(out).not.toContain("SQLite");
    expect(out).not.toContain("journal");
    expect(out).not.toContain("print");
  });
});

describe("ChatGPT adapter, signed-in app shell 2026-12 (synthetic fixture)", () => {
  const url = new URL("https://chatgpt.com/c/abc-signed-in-1");

  it("reads user bubbles and final answers per virtualized turn, without buttons or role headings", () => {
    const snap = chatgpt.snapshot(load("chatgpt-signedin-2026.html"), url);
    expect(snap.conversationId).toBe("abc-signed-in-1");
    expect(snap.title).toBe("Backup plan");
    expect(snap.streaming).toBe(false);
    expect(snap.turns.map((t) => `${t.index}/${t.role}`)).toEqual(["0/user", "1/assistant", "2/user", "3/assistant"]);
    expect(snap.turns[0].text).toBe("How often should I back up?");
    const a = snap.turns[1].text;
    expect(a).toContain("## Schedule");
    expect(a).toContain("- Keep 14 copies");
    for (const junk of ["ChatGPT said", "You said", "Copy", "Share", "Edit"]) expect(a + snap.turns[0].text).not.toContain(junk);
    expect(snap.turns[3].text).toBe("On a second drive.");
  });

  it("lists an uploaded file whose tile matches no known chip selector, but not a file name written in the message", () => {
    const doc = load("chatgpt-signedin-2026.html");
    const bubble = doc.querySelector("[data-user-message-bubble]")!;
    // Unknown tile markup (invented): the file name is the tile's own label, outside the message text.
    bubble.insertAdjacentHTML("beforebegin",
      '<div class="group relative rounded-2xl"><div class="flex"><div class="truncate font-semibold">Offer letter_TEST.pdf</div><div class="text-token-text-secondary">PDF</div></div></div>');
    bubble.querySelector(".whitespace-pre-wrap")!.textContent = "plan.xlsx";
    const snap = chatgpt.snapshot(doc, url);
    expect(snap.turns[0].attachments).toEqual([{ name: "Offer letter_TEST.pdf", kind: "pdf", url: null }]);
    expect(snap.turns[0].text).toBe("plan.xlsx");
  });

  it("uses the page's conversation id when the URL has none, and numeric turn numbers when present", () => {
    const doc = load("chatgpt-signedin-2026.html");
    const vt = doc.querySelectorAll("[data-virtualized-turn]");
    vt[0].setAttribute("data-virtualized-turn", "7");
    vt[1].setAttribute("data-virtualized-turn", "8");
    const snap = chatgpt.snapshot(doc, new URL("https://chatgpt.com/"));
    expect(snap.conversationId).toBe("abc-signed-in-1");
    expect(snap.turns.map((t) => t.index)).toEqual([14, 15, 16, 17]);
  });

  it("holds back an answer whose turn is not complete", () => {
    const doc = load("chatgpt-signedin-2026.html");
    doc.querySelectorAll("[data-talvt-turn-state]")[1].setAttribute("data-talvt-turn-state", "streaming");
    const snap = chatgpt.snapshot(doc, url);
    expect(snap.streaming).toBe(true);
    expect(snap.turns[3].complete).toBe(false);
    expect(snap.turns[1].complete).toBe(true);
  });
});
