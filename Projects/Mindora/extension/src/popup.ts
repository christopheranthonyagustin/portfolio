import type { QueueStatus } from "./queue";
import { describeCheck, type VaultReply, type VaultStatus } from "./vault";

// Toolbar popup: is Mindora reachable, which vault it uses, and the capture queue. Settings live on the options page.

const $ = (id: string) => document.getElementById(id)!;

function set(id: string, text: string, ok?: boolean): void {
  const el = $(id);
  el.textContent = text;
  el.className = ok === undefined ? "" : ok ? "ok" : "err";
}

async function refresh(): Promise<void> {
  const q = (await chrome.runtime.sendMessage({ type: "status" })) as QueueStatus;
  set("queue", q.pending > 0 ? `${q.pending} conversation(s) waiting` : q.lastSuccessAt ? `Up to date (last delivered ${new Date(q.lastSuccessAt).toLocaleString()})` : "Nothing captured yet", !q.authProblem);

  const r = (await chrome.runtime.sendMessage({ type: "vault-status" })) as VaultReply<VaultStatus>;
  if (!r.ok) {
    set("conn", r.error, false);
    set("vault", "Unknown (Mindora not reachable)", false);
    return;
  }
  set("conn", "Connected", true);
  set("vault", `${r.data.active.path}: ${describeCheck(r.data.active)}`, r.data.active.ok);
  const notice = $("notice");
  if (r.data.restartRequired) {
    notice.textContent = `Saved vault ${r.data.configuredPath} is used after Mindora restarts.`;
    notice.hidden = false;
  }
}

$("open").addEventListener("click", () => void chrome.runtime.openOptionsPage());
void refresh();
