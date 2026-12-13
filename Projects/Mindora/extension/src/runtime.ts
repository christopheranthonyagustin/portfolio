import { DEFAULT_SETTINGS, type Settings } from "./types";
import type { KV } from "./queue";

export const SETTINGS_KEY = "mindora.settings.v1";
/** Per-provider diagnostics written by content scripts: when a page was last seen and how many messages it showed. */
export const SEEN_KEY = "mindora.seen.v1";
export interface SeenInfo { at: number; turns: number; streaming: boolean; outline?: string }

/** Origins the content script needs, per provider. */
export const PROVIDER_ORIGINS: Record<"chatgpt" | "claude" | "gemini", string[]> = {
  chatgpt: ["https://chatgpt.com/*", "https://chat.openai.com/*"],
  claude: ["https://claude.ai/*"],
  gemini: ["https://gemini.google.com/*"],
};

export const chromeKV: KV = {
  async get<T>(key: string) {
    const r = await chrome.storage.local.get(key);
    return r[key] as T | undefined;
  },
  async set<T>(key: string, value: T) {
    await chrome.storage.local.set({ [key]: value });
  },
};

export async function getSettings(): Promise<Settings> {
  const s = await chromeKV.get<Partial<Settings>>(SETTINGS_KEY);
  return { ...DEFAULT_SETTINGS, ...s, providers: { ...DEFAULT_SETTINGS.providers, ...(s?.providers ?? {}) } };
}

export async function saveSettings(s: Settings): Promise<void> {
  await chromeKV.set(SETTINGS_KEY, s);
}

export function browserName(ua = navigator.userAgent): string {
  if (/Firefox\//.test(ua)) return "firefox";
  if (/Edg\//.test(ua)) return "edge";
  if (/OPR\//.test(ua)) return "opera";
  if (/Brave/.test(ua)) return "brave";
  if (/Chrome\//.test(ua)) return "chrome";
  return "unknown";
}
