import type { Adapter, CapturedTurn, MediaRef, PageSnapshot } from "../types";
import { attachments, safeId, turn } from "../dom";

/*
 * Provider adapters read only what is visible in the page DOM. Selectors are isolated here, so a provider UI
 * change is fixed in one place. Each adapter lists several selectors from most to least specific; when none
 * matches, the adapter returns no turns (and nothing is captured) rather than guessing.
 *
 * The selectors were written against provider markup as documented in the synthetic fixtures under
 * tests/fixtures. They are not verified against the live sites by the automated tests; see
 * docs/personal/compatibility-matrix.md.
 */

function firstMatchAll(root: ParentNode, selectors: string[]): Element[] {
  for (const s of selectors) {
    const found = Array.from(root.querySelectorAll(s));
    if (found.length > 0) return found;
  }
  return [];
}

function anyMatch(root: ParentNode, selectors: string[]): boolean {
  return selectors.some((s) => root.querySelector(s) !== null);
}

/** Drops empty turns and renumbers sequentially in page order. */
function finalize(turns: CapturedTurn[]): CapturedTurn[] {
  return turns.filter((t) => t.text.length > 0 || t.attachments.length > 0).map((t, i) => ({ ...t, index: i }));
}

function pageTitle(doc: Document, suffixes: RegExp): string | null {
  const t = doc.title.replace(suffixes, "").trim();
  return t.length > 0 ? t : null;
}

// ------------------------------------------------------------------------------------------------ ChatGPT
export function chatgptId(pathname: string): string | null {
  const seg = /\/u?c\/([^/]+)/.exec(pathname)?.[1];
  if (!seg) return null;
  try {
    return safeId(decodeURIComponent(seg));
  } catch {
    return null;
  }
}

export const chatgpt: Adapter = {
  provider: "chatgpt",
  matches: (u) => u.hostname === "chatgpt.com" || u.hostname === "chat.openai.com",
  // /c/<id> (signed in), /uc/<id> (signed out), /g/<gpt>/c/<id> (custom GPTs)
  // Ids may contain a colon (local chats: /c/local-chatgpt:<uuid>, percent-encoded in the address), so the whole
  // path segment is taken and decoded; truncating at the colon merged every local chat into one conversation.
  conversationId: (u) => chatgptId(u.pathname),
  snapshot(doc, url): PageSnapshot {
    const streaming = anyMatch(doc, [
      '[data-testid="stop-button"]',
      'button[aria-label="Stop streaming"]',
      'button[aria-label="Stop generating"]',
      ".result-streaming",
      '[data-message-role="assistant"] [data-assistant-markdown-root] [aria-busy="true"]',
    ]);
    const files = '[data-testid="file-attachment"], .file-tile, [data-user-message-attachment], [data-message-attachment]';
    // Current markup (2026-12): <ol data-conversation-transcript><li data-message-role="user|assistant">.
    // Older markup: <div data-message-author-role="user|assistant">. Both are supported.
    const nodes = firstMatchAll(doc, ["li[data-message-role]", "[data-message-role]", "[data-message-author-role]"]);
    if (nodes.length === 0 && doc.querySelector("[data-chatgpt-assistant-response], [data-user-message-bubble]")) {
      return signedInShell(doc, url, files, this.conversationId(url));
    }
    const turns = nodes.map((el, i) => {
      const role = (el.getAttribute("data-message-role") ?? el.getAttribute("data-message-author-role")) === "user" ? "user" : "assistant";
      const content =
        role === "user"
          ? el.querySelector("[data-user-message-bubble], .whitespace-pre-wrap") ?? el
          : el.querySelector("[data-assistant-markdown-root], .markdown") ?? el;
      const last = i === nodes.length - 1;
      const incomplete = last && role === "assistant" && (streaming || content.classList.contains("result-streaming"));
      // Attachment chips sit beside the text container, so they are read from the whole message.
      return { ...turn(i, role, content, !incomplete, url.href, files, el), attachments: attachments(el, files, url.href) };
    });
    const idAttr = safeId(doc.querySelector("[data-conversation-id]")?.getAttribute("data-conversation-id"));
    return {
      provider: "chatgpt",
      conversationId: this.conversationId(url) ?? idAttr,
      title: pageTitle(doc, /\s*[|-]\s*ChatGPT\s*$|^ChatGPT(:.*)?$/i),
      turns: finalize(turns.filter((t) => t.role === "user" || t.role === "assistant")),
      streaming,
    };
  },
};
/**
 * Signed-in ChatGPT app shell (observed 2026-12-06): each exchange is a [data-virtualized-turn] holding a user bubble
 * ([data-user-message-bubble]) and an answer ([data-chatgpt-assistant-response]); a turn that is still being written
 * has [data-talvt-turn-state] other than "complete". Turns are virtualized: only the exchanges near the scroll position
 * are in the page, so page order is NOT a turn number. Numbering by page order gave different messages the same number
 * as the page scrolled, and each was stored as a "new version" of the other (2026-12-06: 448 versions for 18 turns).
 * So: when the page gives a turn number, it is the index. Otherwise each message is identified by the exchange's stable
 * key ([data-turn-key], or the message id) and the receiver places it by that key and the visible order. An exchange
 * with neither a number nor a key is skipped rather than guessed.
 */
function signedInShell(doc: Document, url: URL, files: string, urlId: string | null): PageSnapshot {
  const containers = Array.from(doc.querySelectorAll("[data-virtualized-turn]"));
  const groups: Element[] = containers.length > 0 ? containers : [doc.body];
  const turns: CapturedTurn[] = [];
  let streaming = false;
  const order: string[] = [];
  groups.forEach((group, g) => {
    const numbered = /^\d+$/.test(group.getAttribute("data-virtualized-turn") ?? "");
    const n = numbered ? Number(group.getAttribute("data-virtualized-turn")) : g;
    const exchange = numbered ? null : exchangeKey(group);
    if (!numbered && exchange === null) return; // position unknown and no stable key: skip, never guess
    const state = group.querySelector("[data-talvt-turn-state]")?.getAttribute("data-talvt-turn-state");
    const busy = state !== undefined && state !== null && state !== "complete";
    if (busy) streaming = true;
    const user = group.querySelector("[data-user-message-bubble]");
    if (user) {
      const content = user.querySelector(".whitespace-pre-wrap") ?? user;
      const t: CapturedTurn = { ...turn(2 * n, "user", content, true, url.href, files, user.parentElement ?? user), attachments: attachments(user.parentElement ?? user, files, url.href) };
      if (exchange) { t.key = exchange + ":user"; order.push(t.key); }
      turns.push(t);
    }
    const answers = Array.from(group.querySelectorAll("[data-chatgpt-assistant-response]"));
    const answer = answers.find((a) => a.hasAttribute("data-final-response")) ?? answers[answers.length - 1];
    if (answer) {
      const content = answer.querySelector("[data-markdown-text-style=assistant-message], [data-dil-response], [data-response-body]") ?? answer;
      const t = turn(2 * n + 1, "assistant", content, !busy, url.href, undefined, answer);
      if (exchange) { t.key = exchange + ":assistant"; order.push(t.key); }
      turns.push(t);
    }
  });
  const idAttr = safeId(doc.querySelector("[data-chatgpt-selection-conversation-id]")?.getAttribute("data-chatgpt-selection-conversation-id"));
  return {
    provider: "chatgpt",
    conversationId: urlId ?? idAttr,
    title: pageTitle(doc, /\s*[|-]\s*ChatGPT\s*$|^ChatGPT(:.*)?$/i),
    // Indexes are kept (not renumbered) so a partly rendered, virtualized page cannot shift turns onto each other.
    turns: turns.filter((t) => t.text.length > 0 || t.attachments.length > 0),
    streaming,
    order: order.length > 0 ? order : undefined,
  };
}

/** Stable identity of one exchange in the signed-in shell, or null when the page shows none. */
function exchangeKey(group: Element): string | null {
  const raw =
    group.querySelector("[data-turn-key]")?.getAttribute("data-turn-key") ??
    group.querySelector("[data-message-id]")?.getAttribute("data-message-id") ??
    group.querySelector("[data-chatgpt-selection-message-id]")?.getAttribute("data-chatgpt-selection-message-id") ??
    group.querySelector("[data-dil-source-message-id]")?.getAttribute("data-dil-source-message-id") ??
    "";
  const k = raw.trim();
  return /^[\w:.-]{1,150}$/.test(k) ? k : null;
}

// ------------------------------------------------------------------------------------------------ Claude
/** User and assistant messages. Several forms are listed because the markup differs between releases and browsers. */
const CLAUDE_USER = '[data-testid="user-message"]';
const CLAUDE_MESSAGE = `${CLAUDE_USER}, [data-testid="assistant-message"], .font-claude-response, .font-claude-message`;
const CLAUDE_FILES = '[data-testid="file-thumbnail"], [data-testid="attachment"], [data-testid*="file-thumbnail"], [data-testid="uploaded-file"]';
/**
 * Interface parts of a Claude answer that are not the answer: tool-use rows ("Read memory", "Searched the web") and
 * their summaries, thinking blocks, artifact cards ("Code · Version 2", "Click to open"), action bars, timestamps.
 */
const CLAUDE_CHROME = [
  "button", "time", "details", "[role=button]", "[role=tooltip]",
  '[data-testid*="tool"]', '[class*="tool-use"]', '[data-testid*="thinking"]', '[class*="thinking"]',
  '[data-testid*="artifact"]', '[class*="artifact-block"]', '[data-testid^="action-bar"]', '[data-testid="message-actions"]',
].join(", ");
/** Rendered Markdown blocks of an answer; an answer that used tools has several, separated by tool rows. */
const CLAUDE_MARKDOWN = ".standard-markdown, .progressive-markdown";

/** Keeps only the outermost of nested matches (a response wrapper and the response inside it are one message). */
function outermost(nodes: Element[]): Element[] {
  return nodes.filter((n) => !nodes.some((o) => o !== n && o.contains(n)));
}

/** The answer text of a Claude response without interface parts. */
function claudeAnswer(el: Element): Element {
  const clone = el.cloneNode(true) as Element;
  clone.querySelectorAll(CLAUDE_CHROME).forEach((n) => n.remove());
  const blocks = outermost(Array.from(clone.querySelectorAll(CLAUDE_MARKDOWN)));
  if (blocks.length === 0) return clone;
  const doc = el.ownerDocument;
  const wrap = doc.createElement("div");
  for (const b of blocks) wrap.appendChild(b);
  return wrap;
}

/** Artifact cards are named, but their content is not in the message: listed as referenced, never as captured. */
function claudeArtifacts(el: Element): MediaRef[] {
  return Array.from(el.querySelectorAll('[data-testid*="artifact"], [class*="artifact-block"]'))
    .filter((a, _, all) => !all.some((o) => o !== a && o.contains(a)))
    .map((a) => {
      const title = (a.querySelector("[class*=title], .leading-tight, h3, h4")?.textContent ?? a.textContent ?? "").replace(/\s+/g, " ").trim();
      return { type: "file" as const, name: "Artifact: " + (title.slice(0, 120) || "untitled"), url: null, note: "artifact content is shown in a side panel, not in the message; not captured" };
    });
}

export const claude: Adapter = {
  provider: "claude",
  matches: (u) => u.hostname === "claude.ai",
  // /chat/<uuid>, also when opened from a project (/project/<pid>/chat/<uuid> and similar nested paths).
  conversationId: (u) => safeId(/\/chat\/([A-Za-z0-9-]+)/.exec(u.pathname)?.[1]),
  snapshot(doc, url): PageSnapshot {
    const streaming = anyMatch(doc, ['[data-is-streaming="true"]', 'button[aria-label="Stop response"]', 'button[aria-label="Stop"]']);
    const nodes = outermost(Array.from(doc.querySelectorAll(CLAUDE_MESSAGE)));
    const turns = nodes.map((el, i) => {
      const role = el.matches(CLAUDE_USER) ? "user" : "assistant";
      const container = el.closest("[data-is-streaming]");
      const incomplete = role === "assistant" && container?.getAttribute("data-is-streaming") === "true";
      if (role === "user") {
        // File chips sit beside the message bubble, inside the same turn container.
        const scope = el.closest("[data-test-render-count]") ?? el.parentElement ?? el;
        const t = turn(i, role, el, true, url.href, CLAUDE_FILES, scope);
        return { ...t, attachments: attachments(scope, CLAUDE_FILES, url.href) };
      }
      const t = turn(i, role, claudeAnswer(el), !incomplete, url.href, undefined, el);
      return { ...t, media: [...(t.media ?? []), ...claudeArtifacts(el)] };
    });
    return {
      provider: "claude",
      conversationId: this.conversationId(url),
      title: pageTitle(doc, /\s*-\s*Claude\s*$|^Claude$/i),
      turns: finalize(turns),
      streaming,
    };
  },
};

// ------------------------------------------------------------------------------------------------ Gemini
export const gemini: Adapter = {
  provider: "gemini",
  matches: (u) => u.hostname === "gemini.google.com",
  conversationId: (u) => safeId(/\/app\/([A-Za-z0-9_-]+)/.exec(u.pathname)?.[1]),
  snapshot(doc, url): PageSnapshot {
    const streaming = anyMatch(doc, [
      'model-response [aria-busy="true"]',
      'button[aria-label="Stop response"]',
      "model-response .pending",
    ]);
    const nodes = firstMatchAll(doc, ["user-query, model-response"]);
    const turns = nodes.map((el, i) => {
      const isUser = el.tagName.toLowerCase() === "user-query";
      const content = isUser
        ? el.querySelector(".query-text") ?? el
        : el.querySelector("message-content .markdown, message-content, .model-response-text") ?? el;
      const last = i === nodes.length - 1;
      const incomplete = !isUser && last && streaming;
      return turn(i, isUser ? "user" : "assistant", content, !incomplete, url.href, "uploader-file-preview, .file-preview-container", el);
    });
    return {
      provider: "gemini",
      conversationId: this.conversationId(url),
      title: pageTitle(doc, /\s*-\s*Gemini\s*$|^Gemini$|^Google Gemini$/i),
      turns: finalize(turns),
      streaming,
    };
  },
};

export const adapters: Adapter[] = [chatgpt, claude, gemini];

export function adapterFor(url: URL): Adapter | null {
  return adapters.find((a) => a.matches(url)) ?? null;
}
