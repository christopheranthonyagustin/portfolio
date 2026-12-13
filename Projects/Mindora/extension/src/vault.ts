import { isLoopback } from "./queue";

/*
 * Vault settings live in the Mindora runtime, not in the browser. A browser extension cannot read C:\portfolio, so it
 * only asks the running Mindora worker (loopback receiver, pairing token) to report, check or change the vault folder.
 * Nothing about the vault is stored in the extension.
 */

export interface VaultCheck {
  path: string;
  ok: boolean;
  exists: boolean;
  readable: boolean;
  obsidianFolder: boolean;
  markdownFiles: number;
  countIncomplete: boolean;
  problems: string[];
  warnings: string[];
}

export interface VaultStatus {
  active: VaultCheck;
  configuredPath: string | null;
  restartRequired: boolean;
  environmentOverride: string | null;
  publishingEnabled: boolean;
  knowledgeFolder: string;
  indexedSources: number;
}

export interface VaultSaveResult {
  saved: boolean;
  restartRequired: boolean;
  check: VaultCheck;
  environmentOverride?: string | null;
}

export type VaultReply<T> = { ok: true; data: T } | { ok: false; error: string };

/** Calls a vault endpoint of the local Mindora receiver. Refuses anything that is not a loopback address. */
export async function vaultRequest<T>(
  receiverUrl: string,
  token: string,
  path: "/v1/vault" | "/v1/vault/check",
  body?: { path: string },
  fetchImpl: typeof fetch = fetch,
): Promise<VaultReply<T>> {
  if (!token) return { ok: false, error: "Not paired yet: enter the pairing token from 'mindora pair' and save." };
  let url: URL;
  try {
    url = new URL(path, receiverUrl);
  } catch {
    return { ok: false, error: "The receiver URL is not valid." };
  }
  if (!isLoopback(url)) return { ok: false, error: "The receiver must be on this computer (127.0.0.1 or localhost)." };
  let res: Response;
  try {
    res = await fetchImpl(url.toString(), {
      method: body ? "POST" : "GET",
      headers: body ? { "content-type": "application/json", authorization: `Bearer ${token}` } : { authorization: `Bearer ${token}` },
      body: body ? JSON.stringify(body) : undefined,
    });
  } catch (e) {
    return { ok: false, error: `Mindora is not running or not reachable (${e instanceof Error ? e.message : String(e)}). Start it with scripts\\start.ps1.` };
  }
  if (res.status === 401) return { ok: false, error: "Mindora refused the pairing token: run 'mindora pair' and paste the token again." };
  if (res.status === 403) return { ok: false, error: "Mindora refused this browser origin (see Receiver.AllowedOrigins in config.json)." };
  if (res.status === 404) return { ok: false, error: "This Mindora version has no vault settings yet: update Mindora (scripts\\install.ps1)." };
  let data: unknown;
  try {
    data = await res.json();
  } catch {
    return { ok: false, error: `Mindora answered ${res.status} without a readable body.` };
  }
  // 422 = the folder was refused; the body explains why, so it is passed through as data.
  if (!res.ok && res.status !== 422) {
    const err = (data as { error?: string })?.error;
    return { ok: false, error: err ? `Mindora: ${err}` : `Mindora answered ${res.status}.` };
  }
  return { ok: true, data: data as T };
}

/** One-line summary of a vault check, for the popup and the settings page. */
export function describeCheck(c: VaultCheck): string {
  if (!c.ok) return c.problems[0] ?? "The folder cannot be used.";
  const notes = `${c.markdownFiles.toLocaleString()}${c.countIncomplete ? "+" : ""} Markdown note(s)`;
  return c.obsidianFolder ? `Obsidian vault found, ${notes}.` : `Folder readable, ${notes} (no .obsidian folder).`;
}
