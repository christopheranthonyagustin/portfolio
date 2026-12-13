import type { AttachmentRef, CapturedTurn, CodeBlock, LinkRef, MediaRef, Role } from "./types";

/** Elements that are page chrome inside a message (toolbars, copy buttons, icons), never content. */
const SKIP = new Set(["BUTTON", "SVG", "svg", "SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "TEXTAREA", "INPUT", "SELECT"]);

/** Page chrome inside messages: action rows, copy buttons, ads, live regions, language headers. */
const IGNORE = [
  "[data-mindora-ignore]", ".sr-only", ".cdk-visually-hidden", ".screen-reader-only", ".visually-hidden", ".code-header", ".code-block-decoration",
  "[data-message-content-controls]", "[data-message-actions]", "[data-assistant-message-actions]", "[data-user-message-actions]",
  "[data-conversation-ads-supplement]", "[data-conversation-inline-beacon-slot]", "[data-message-intervention]",
  "[data-d-overflow-edges]", "[data-markdown-copy=exclude]", "[data-assistant-placeholder-slot]", "[role=status]", "h4[data-message-attribution]",
  // Timestamps and per-message tooltips change while the page is open (Claude: "2 minutes ago").
  "time", "[role=tooltip]", "[data-state=delayed-open]", "[data-testid^=action-bar]", "[data-testid=message-timestamp]",
].join(", ");

/** A heading that only names the speaker: Gemini renders "You said <first words…>" before every message of yours. */
const SPEAKER_LABEL = /^(?:You|Gemini|ChatGPT|Claude) said\b/i;

export interface Serialized {
  text: string;
  codeBlocks: CodeBlock[];
  tables: string[];
  links: LinkRef[];
}

/** Language of a code block from common class conventions (language-ts, lang-py, hljs language-x). */
export function codeLanguage(pre: Element): string | null {
  const candidates = [pre.querySelector("code"), pre];
  for (const el of candidates) {
    if (!el) continue;
    const cls = el.getAttribute("class") ?? "";
    const m = /(?:^|\s)(?:language|lang)-([\w+#.-]+)/.exec(cls);
    if (m) return m[1].toLowerCase();
    const data = el.getAttribute("data-language") ?? el.getAttribute("data-code-language");
    if (data) return data.toLowerCase();
  }
  // ChatGPT and Gemini render the language in a small header above <pre>; read it only when it is a short label.
  const header = pre.parentElement?.querySelector("[data-code-language], .code-block-decoration, .code-header");
  const label = header?.getAttribute("data-code-language") ?? header?.textContent?.trim();
  return label && /^[\w+#.-]{1,20}$/.test(label) ? label.toLowerCase() : null;
}

function tableToMarkdown(table: Element): string {
  const rows = Array.from(table.querySelectorAll("tr")).map((tr) =>
    Array.from(tr.querySelectorAll("th,td")).map((c) => (c.textContent ?? "").replace(/\s+/g, " ").replace(/\|/g, "\\|").trim()),
  );
  if (rows.length === 0) return "";
  const width = Math.max(...rows.map((r) => r.length));
  const pad = (r: string[]) => [...r, ...Array(width - r.length).fill("")];
  const lines = [`| ${pad(rows[0]).join(" | ")} |`, `| ${Array(width).fill("---").join(" | ")} |`];
  for (const r of rows.slice(1)) lines.push(`| ${pad(r).join(" | ")} |`);
  return lines.join("\n");
}

/** Safe link target: only absolute http(s) links are kept (no javascript:, data:, blob:). */
export function safeHref(href: string | null, base: string): string | null {
  if (!href) return null;
  try {
    const u = new URL(href, base);
    if (u.protocol !== "https:" && u.protocol !== "http:") return null;
    // Tracking parameters added by providers (utm_source=chatgpt.com) are not part of the source.
    for (const k of [...u.searchParams.keys()]) if (k.toLowerCase().startsWith("utm_")) u.searchParams.delete(k);
    return u.toString();
  } catch {
    return null;
  }
}

/** Converts visible message DOM into Markdown-like text while collecting code, tables and links. */
export function serialize(root: Element, baseUrl = "https://invalid.local/"): Serialized {
  const codeBlocks: CodeBlock[] = [];
  const tables: string[] = [];
  const links: LinkRef[] = [];

  const walk = (node: Node, listDepth: number): string => {
    if (node.nodeType === 3) return (node.textContent ?? "").replace(/\s+/g, " ");
    if (node.nodeType !== 1) return "";
    const el = node as Element;
    const tag = el.tagName.toUpperCase();
    if (SKIP.has(el.tagName) || SKIP.has(tag)) return "";
    if (el.getAttribute("aria-hidden") === "true" || el.hasAttribute("hidden")) return "";
    // Code-block headers only repeat the language label, which is kept on the fence instead.
    if (el.matches(IGNORE)) return "";
    // Screen-reader speaker labels ("You said …", "Gemini said") rendered as headings, whatever class hides them.
    if (/^H[1-6]$/.test(tag) && SPEAKER_LABEL.test((el.textContent ?? "").trim())) return "";
    // A short label right before a code block ("python") is the block's language, already kept on the fence.
    if (el.nextElementSibling?.tagName.toUpperCase() === "PRE" && /^[\w+#.-]{1,20}$/.test((el.textContent ?? "").trim())) return "";

    const kids = () => Array.from(el.childNodes).map((c) => walk(c, listDepth)).join("");
    switch (tag) {
      case "PRE": {
        const code = (el.querySelector("code") ?? el).textContent ?? "";
        const language = codeLanguage(el);
        codeBlocks.push({ language, code: code.replace(/\n$/, "") });
        return `\n\n\`\`\`${language ?? ""}\n${code.replace(/\n$/, "")}\n\`\`\`\n\n`;
      }
      case "CODE":
        return "`" + (el.textContent ?? "") + "`";
      case "TABLE": {
        const md = tableToMarkdown(el);
        if (md) tables.push(md);
        return `\n\n${md}\n\n`;
      }
      case "BR":
        return "\n";
      case "HR":
        return "\n\n---\n\n";
      case "H1": case "H2": case "H3": case "H4": case "H5": case "H6":
        return `\n\n${"#".repeat(Number(tag[1]))} ${kids().trim().replace(/^\*\*([^*]+)\*\*$/, "$1")}\n\n`;
      case "P": case "DIV": case "SECTION": case "ARTICLE": case "BLOCKQUOTE": {
        const inner = kids();
        if (tag === "BLOCKQUOTE") return `\n\n${inner.trim().split("\n").map((l) => "> " + l).join("\n")}\n\n`;
        return `\n${inner}\n`;
      }
      case "UL": case "OL": {
        let i = 0;
        const items = Array.from(el.children)
          .filter((c) => c.tagName.toUpperCase() === "LI")
          .map((li) => {
            i++;
            const marker = tag === "OL" ? `${i}.` : "-";
            const body = Array.from(li.childNodes).map((c) => walk(c, listDepth + 1)).join("").trim().replace(/\n{2,}/g, "\n");
            return `${"  ".repeat(listDepth)}${marker} ${body}`;
          });
        return `\n${items.join("\n")}\n`;
      }
      case "A": {
        const text = kids().trim();
        const href = safeHref(el.getAttribute("href"), baseUrl);
        if (!href) return text;
        links.push({ text, href });
        return text && text !== href ? `[${text}](${href})` : href;
      }
      case "STRONG": case "B":
        return `**${kids().trim()}**`;
      case "EM": case "I":
        return `*${kids().trim()}*`;
      default:
        return kids();
    }
  };

  const text = walk(root, 0)
    .replace(/[ \t]+\n/g, "\n")
    .replace(/\n{3,}/g, "\n\n")
    .trim();
  return { text, codeBlocks, tables, links };
}

/** A whole label that is a file name with a document, data, archive or media extension. */
const FILE_NAME = /^[^\n\\/:*?"<>|]{1,200}\.(pdf|docx?|xlsx?|xlsm|csv|tsv|pptx?|txt|md|json|xml|html?|rtf|odt|ods|zip|png|jpe?g|gif|webp|heic|mp3|m4a|wav|mp4|mov)$/i;
/** Message text and code: a file name written there is prose, not an uploaded file. */
const PROSE = ".whitespace-pre-wrap, [data-assistant-markdown-root], .markdown, p, li, pre, code, td, th";

/**
 * Fallback when no known chip selector matches (the chip markup changes often; 2026-12-07: none of 1,173 captured turns
 * had an attachment). An upload tile shows the file name as its own label, outside the message text. Only the innermost
 * element whose label is exactly a file name counts, so a file name written in the message is never taken for an upload.
 */
function fileChips(root: Element): Element[] {
  const label = (el: Element) => (el.getAttribute("aria-label") ?? el.getAttribute("title") ?? el.textContent ?? "").replace(/\s+/g, " ").trim();
  const hits = Array.from(root.querySelectorAll("div, span, a, button, figure"))
    .filter((el) => !el.closest(PROSE) && !el.querySelector(PROSE) && FILE_NAME.test(label(el)));
  return hits.filter((el) => !hits.some((o) => o !== el && el.contains(o)));
}

/** Attachment chips shown in a turn (file name only; files themselves are never fetched by the extension). */
export function attachments(root: Element, selector: string, baseUrl: string): AttachmentRef[] {
  const chips = Array.from(root.querySelectorAll(selector));
  return (chips.length > 0 ? chips : fileChips(root))
    .map((el) => {
      const name = (el.getAttribute("aria-label") ?? el.getAttribute("title") ?? el.textContent ?? "").replace(/\s+/g, " ").trim().slice(0, 300);
      const ext = /\.([a-z0-9]{1,8})$/i.exec(name)?.[1]?.toLowerCase() ?? null;
      const url = safeHref(el.getAttribute("href") ?? el.querySelector("a")?.getAttribute("href") ?? null, baseUrl);
      return { name, kind: ext, url };
    })
    .filter((a) => a.name.length > 0);
}

/**
 * Interface text that providers render inside or right after a message: relative timestamps ("2 minutes ago", often
 * twice: visible text plus tooltip), action-button labels, and status words. These change while a page stays open, so
 * left in place they make an unchanged message look edited. Removed only as whole lines at the start or end of a turn.
 */
const UI_LINE = new RegExp(
  "^(?:" +
    "(?:(?:just now|now|yesterday|today|\\d{1,3}\\s*(?:s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|weeks?|mo|months?|y|years?)\\s+ago)\\s*){1,3}" +
    "|(?:copy|copied!?|copy code|retry|edit|share|regenerate|good response|bad response|give positive feedback|give negative feedback|read aloud|more actions|read memory|searched the web|searched project knowledge)" +
  ")$",
  "i",
);

export function stripUiLines(text: string): string {
  const lines = text.split("\n");
  const blank = (l: string) => l.trim().length === 0;
  while (lines.length > 0 && (blank(lines[lines.length - 1]) || UI_LINE.test(lines[lines.length - 1].trim()))) lines.pop();
  while (lines.length > 0 && (blank(lines[0]) || UI_LINE.test(lines[0].trim()))) lines.shift();
  return lines.join("\n");
}

const YOUTUBE = /(^|\.)youtube(-nocookie)?\.com$|^youtu\.be$/i;

/** Readable name for an address: its last path segment, else its host. */
function nameFromUrl(u: string | null): string | null {
  if (!u) return null;
  try {
    const url = new URL(u);
    const seg = decodeURIComponent(url.pathname.split("/").filter(Boolean).pop() ?? "");
    return seg.length > 0 && seg.length <= 120 ? seg : url.hostname;
  } catch {
    return null;
  }
}

/**
 * Files, images, links and videos visible in a turn. Names and addresses only; nothing is fetched. An image whose
 * address only the page can read (blob:, data:) is listed with a note instead of an address. Small icons (favicons,
 * avatars, buttons) are not content and are skipped.
 */
export function collectMedia(root: Element, baseUrl: string, fileSelector?: string): MediaRef[] {
  const out: MediaRef[] = [];
  const seen = new Set<string>();
  const add = (m: MediaRef) => {
    const k = `${m.type}|${m.url ?? ""}|${m.url ? "" : m.name}`;
    if (seen.has(k)) return;
    seen.add(k);
    out.push(m);
  };
  if (fileSelector) for (const a of attachments(root, fileSelector, baseUrl)) add({ type: "file", name: a.name, url: a.url });
  for (const img of Array.from(root.querySelectorAll("img"))) {
    if (img.closest(IGNORE) || img.closest("button")) continue;
    const src = img.getAttribute("src") ?? "";
    const w = Number(img.getAttribute("width") ?? "0");
    const h = Number(img.getAttribute("height") ?? "0");
    if ((w > 0 && w <= 32) || (h > 0 && h <= 32) || /favicon|avatar|icon/i.test(src + " " + (img.getAttribute("class") ?? ""))) continue;
    if (img.getAttribute("role") === "presentation" || img.getAttribute("aria-hidden") === "true") continue;
    const url = safeHref(src, baseUrl);
    const alt = (img.getAttribute("alt") ?? "").replace(/\s+/g, " ").trim().slice(0, 300);
    if (url) add({ type: "image", name: alt || nameFromUrl(url) || "image", url });
    else if (src) add({ type: "image", name: alt || "image", url: null, note: "image only visible inside the page (blob/data address); not captured" });
  }
  const linkLike = Array.from(root.querySelectorAll("a[href], iframe[src]"));
  for (const el of linkLike) {
    if (el.closest(IGNORE)) continue;
    const isFrame = el.tagName.toUpperCase() === "IFRAME";
    const url = safeHref(el.getAttribute(isFrame ? "src" : "href"), baseUrl);
    if (!url) continue;
    const host = new URL(url).hostname;
    if (host === new URL(baseUrl).hostname) continue; // the provider's own navigation, not a source
    const text = isFrame ? el.getAttribute("title") ?? "" : (el.textContent ?? "");
    const name = text.replace(/\s+/g, " ").trim().slice(0, 300) || nameFromUrl(url) || url;
    add({ type: YOUTUBE.test(host) ? "youtube" : isFrame ? "link" : "link", name, url });
  }
  return out;
}

export function turn(index: number, role: Role, el: Element, complete: boolean, baseUrl: string, attachmentSelector?: string, mediaRoot?: Element): CapturedTurn {
  // Attachment chips are recorded separately, so their labels are not repeated in the message text.
  let content = el;
  if (attachmentSelector) {
    content = el.cloneNode(true) as Element;
    content.querySelectorAll(attachmentSelector).forEach((a) => a.remove());
  }
  const s = serialize(content, baseUrl);
  return {
    index,
    role,
    text: stripUiLines(s.text),
    complete,
    codeBlocks: s.codeBlocks,
    tables: s.tables,
    links: s.links,
    attachments: attachmentSelector ? attachments(el, attachmentSelector, baseUrl) : [],
    media: collectMedia(mediaRoot ?? el, baseUrl, attachmentSelector),
  };
}

/** Conversation ids must match the receiver's safe-id rule. */
export function safeId(id: string | null | undefined): string | null {
  return id && /^[A-Za-z0-9_\-:.]{1,200}$/.test(id) ? id : null;
}

/**
 * Structure-only outline of a page for diagnosing selector breakage: tag names, class tokens and data-* and role
 * attribute names. Attribute values are kept only when they are short lowercase words (like "user" or
 * "assistant"), so ids, titles and message text never appear. Repeated identical siblings are collapsed.
 */
export function layoutOutline(root: Element, maxLines = 700, maxDepth = 40): string {
  const lines: string[] = [];
  const word = /^[a-z][a-z0-9-]{0,24}$/;
  const sig = (el: Element): string => {
    const parts = [el.tagName.toLowerCase()];
    const cls = Array.from(el.classList).filter((c) => /^[A-Za-z][\w:-]{0,40}$/.test(c)).slice(0, 6);
    if (cls.length) parts.push("." + cls.join("."));
    for (const a of Array.from(el.attributes)) {
      if (!(a.name.startsWith("data-") || a.name === "role" || a.name === "aria-busy" || a.name === "contenteditable")) continue;
      parts.push(word.test(a.value) ? `[${a.name}=${a.value}]` : `[${a.name}]`);
    }
    if (el.shadowRoot) parts.push("#shadow-root");
    return parts.join("");
  };
  const walk = (el: Element, depth: number): void => {
    if (lines.length >= maxLines || depth > maxDepth) return;
    const tag = el.tagName.toUpperCase();
    if (tag === "SVG" || tag === "SCRIPT" || tag === "STYLE" || tag === "NOSCRIPT" || tag === "TEMPLATE" || tag === "PATH") return;
    lines.push("  ".repeat(depth) + sig(el));
    const kids = [...Array.from(el.children), ...(el.shadowRoot ? Array.from(el.shadowRoot.children) : [])];
    let prev = "";
    let repeat = 0;
    for (const k of kids) {
      const s = sig(k);
      if (s === prev && k.children.length === 0) { repeat++; continue; }
      if (repeat) lines.push("  ".repeat(depth + 1) + `(…${repeat} more)`);
      repeat = 0;
      prev = s;
      walk(k, depth + 1);
    }
    if (repeat) lines.push("  ".repeat(depth + 1) + `(…${repeat} more)`);
  };
  walk(root, 0);
  if (lines.length >= maxLines) lines.push("(truncated)");
  return lines.join("\n");
}
