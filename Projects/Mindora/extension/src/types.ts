// Wire format shared with the Mindora receiver (src/Mindora.Core/Conversations/Conversations.cs).

export type Provider = "chatgpt" | "claude" | "gemini";
export type Role = "user" | "assistant";

export interface CodeBlock {
  language: string | null;
  code: string;
}

export interface LinkRef {
  text: string;
  href: string;
}

export interface AttachmentRef {
  name: string;
  kind: string | null;
  url: string | null;
}

/**
 * Something visible in a turn that is not message text: an attached file chip, an image, a link or a video.
 * Only what the page shows is recorded (name and address); the content itself is never fetched, so the receiver
 * lists these as referenced, not ingested. Optional on the wire: older receivers ignore it.
 */
export interface MediaRef {
  type: "file" | "image" | "link" | "youtube";
  name: string;
  url: string | null;
  /** Why the content could not be read, when that is known (for example a blob: image only the page can see). */
  note?: string;
}

export interface CapturedTurn {
  index: number;
  role: Role;
  text: string;
  complete: boolean;
  capturedAt?: string;
  codeBlocks: CodeBlock[];
  tables: string[];
  links: LinkRef[];
  attachments: AttachmentRef[];
  media?: MediaRef[];
  /**
   * Stable identity of the message on the page, when the provider gives one and the turn number cannot be read
   * (signed-in ChatGPT renders only the messages near the scroll position). The receiver then places the turn by
   * this key and the visible order instead of trusting `index`.
   */
  key?: string;
}

export interface CapturePayload {
  schemaVersion: "1";
  provider: Provider;
  conversationId: string;
  url: string;
  title?: string;
  /** Keys of all keyed turns visible on the page, in page order (lets the receiver place turns sent on their own). */
  order?: string[];
  browser?: string;
  extensionVersion?: string;
  turns: CapturedTurn[];
}

/** What an adapter reads from the visible page. */
export interface PageSnapshot {
  provider: Provider;
  conversationId: string | null;
  title: string | null;
  turns: CapturedTurn[];
  /** True while the provider is still generating a reply. */
  streaming: boolean;
  /** Keys of keyed turns in page order (see CapturedTurn.key). */
  order?: string[];
}

export interface Adapter {
  provider: Provider;
  matches(url: URL): boolean;
  conversationId(url: URL): string | null;
  snapshot(doc: Document, url: URL): PageSnapshot;
}

export interface Settings {
  receiverUrl: string;
  token: string;
  enabled: boolean;
  providers: Record<Provider, boolean>;
  /** Keep a copy of files you attach to a chat (sent only to the receiver on this computer). Default on. */
  captureFiles?: boolean;
}

export const DEFAULT_SETTINGS: Settings = {
  receiverUrl: "http://127.0.0.1:47821",
  token: "",
  enabled: true,
  providers: { chatgpt: true, claude: true, gemini: true },
};

/** Messages from content scripts to the background worker. */
export type ExtMessage =
  | { type: "capture"; payload: CapturePayload }
  | { type: "status" }
  | { type: "flush" }
  | { type: "seen"; provider: Provider; turns: number; streaming: boolean; outline?: string }
  | { type: "file"; provider: Provider; sha256: string; name: string; conversationId: string | null; data: string }
  | { type: "file-link"; provider: Provider; sha256: string; conversationId: string }
  | { type: "test-connection"; receiverUrl: string; token: string }
  | { type: "vault-status" }
  | { type: "vault-check"; path: string }
  | { type: "vault-save"; path: string };
