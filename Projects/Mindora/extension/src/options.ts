import { chromeKV, getSettings, PROVIDER_ORIGINS, saveSettings, SEEN_KEY, type SeenInfo } from "./runtime";
import type { Provider } from "./types";
import type { QueueStatus } from "./queue";
import { describeCheck, type VaultCheck, type VaultReply, type VaultSaveResult, type VaultStatus } from "./vault";

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
const providers: Provider[] = ["chatgpt", "claude", "gemini"];

function show(msg: string, ok: boolean): void {
  const r = $("result");
  r.textContent = msg;
  r.className = ok ? "ok" : "err";
}

async function load(): Promise<void> {
  const s = await getSettings();
  $<HTMLInputElement>("receiverUrl").value = s.receiverUrl;
  $<HTMLInputElement>("token").value = s.token;
  $<HTMLInputElement>("enabled").checked = s.enabled;
  for (const p of providers) $<HTMLInputElement>(`p-${p}`).checked = s.providers[p];
  await refreshStatus();
  await refreshSites();
  await refreshVault();
}

function vaultResult(msg: string, ok: boolean): void {
  const r = $("vaultResult");
  r.textContent = msg;
  r.className = ok ? "ok" : "err";
}

function showCheck(c: VaultCheck): void {
  const extra = [...c.problems.slice(1), ...c.warnings].join(" ");
  vaultResult(describeCheck(c) + (extra ? " " + extra : ""), c.ok);
}

async function refreshVault(): Promise<void> {
  const r = (await chrome.runtime.sendMessage({ type: "vault-status" })) as VaultReply<VaultStatus>;
  const notice = $("vaultNotice");
  if (!r.ok) {
    $("vaultActive").textContent = "Unknown";
    $("vaultState").textContent = r.error;
    $("vaultState").className = "err";
    $("vaultConfigured").textContent = "–";
    $("vaultSources").textContent = "–";
    notice.hidden = true;
    return;
  }
  const s = r.data;
  $("vaultActive").textContent = s.active.path || "(none)";
  $("vaultState").textContent = describeCheck(s.active);
  $("vaultState").className = s.active.ok ? "ok" : "err";
  $("vaultConfigured").textContent = s.configuredPath ?? "(not set in config.json: Mindora uses its default)";
  $("vaultSources").textContent = s.indexedSources.toLocaleString();
  const input = $<HTMLInputElement>("vaultPath");
  if (!input.value) input.value = s.configuredPath ?? s.active.path;
  const notes: string[] = [];
  if (s.restartRequired) notes.push(`Mindora still uses ${s.active.path}. Restart Mindora (scripts\\restart.ps1) to switch to ${s.configuredPath}.`);
  if (s.environmentOverride) notes.push(`The environment variable ${s.environmentOverride} overrides the saved setting, so changes made here have no effect until it is removed.`);
  notice.textContent = notes.join(" ");
  notice.hidden = notes.length === 0;
}

async function checkVault(): Promise<void> {
  vaultResult("Checking…", true);
  const r = (await chrome.runtime.sendMessage({ type: "vault-check", path: $<HTMLInputElement>("vaultPath").value.trim() })) as VaultReply<VaultCheck>;
  if (!r.ok) vaultResult(r.error, false);
  else showCheck(r.data);
}

async function saveVault(): Promise<void> {
  vaultResult("Saving…", true);
  const r = (await chrome.runtime.sendMessage({ type: "vault-save", path: $<HTMLInputElement>("vaultPath").value.trim() })) as VaultReply<VaultSaveResult>;
  if (!r.ok) return vaultResult(r.error, false);
  if (!r.data.saved) return showCheck(r.data.check);
  vaultResult(
    r.data.restartRequired
      ? `Saved. Restart Mindora (scripts\\restart.ps1) to start using ${r.data.check.path}.`
      : `Saved. Mindora already uses ${r.data.check.path}.`,
    true,
  );
  await refreshVault();
}

async function save(): Promise<void> {
  const s = await getSettings();
  s.receiverUrl = $<HTMLInputElement>("receiverUrl").value.trim();
  s.token = $<HTMLInputElement>("token").value.trim();
  s.enabled = $<HTMLInputElement>("enabled").checked;
  for (const p of providers) s.providers[p] = $<HTMLInputElement>(`p-${p}`).checked;
  await saveSettings(s);
  show("Saved.", true);
}

async function refreshStatus(): Promise<void> {
  const st = (await chrome.runtime.sendMessage({ type: "status" })) as QueueStatus;
  const parts = [`${st.pending} conversation(s) waiting (${st.pendingTurns} turns).`];
  if (st.lastSuccessAt) parts.push(`Last delivered ${new Date(st.lastSuccessAt).toLocaleString()}.`);
  if (st.authProblem) parts.push("The receiver refused the token: pair again.");
  else if (st.lastError && st.pending > 0) parts.push(`Last error: ${st.lastError}`);
  $("status").textContent = parts.join(" ");
  const dead = $("dead");
  dead.replaceChildren(
    ...st.dead.slice(0, 10).map((d) => {
      const li = document.createElement("li");
      li.textContent = `${new Date(d.at).toLocaleString()} ${d.key} (${d.turns} turns) rejected: ${d.error}`;
      return li;
    }),
  );
}

const NAMES: Record<Provider, string> = { chatgpt: "ChatGPT", claude: "Claude", gemini: "Gemini" };
const allOrigins = () => providers.flatMap((p) => PROVIDER_ORIGINS[p]);

async function refreshSites(): Promise<void> {
  const seen = (await chromeKV.get<Partial<Record<Provider, SeenInfo>>>(SEEN_KEY)) ?? {};
  let missing = false;
  const items = await Promise.all(
    providers.map(async (p) => {
      const allowed = await chrome.permissions.contains({ origins: PROVIDER_ORIGINS[p] });
      if (!allowed) missing = true;
      const s = seen[p];
      const li = document.createElement("li");
      let text = `${NAMES[p]}: `;
      if (!allowed) text += "site access NOT allowed, so the page cannot be read.";
      else if (!s) text += "allowed; no page seen yet (open or reload a conversation tab).";
      else {
        text += `page seen ${new Date(s.at).toLocaleTimeString()}, ${s.turns} message(s) found`;
        text += s.streaming ? ", answer still being written." : ".";
        if (s.turns === 0) text += " If a conversation is open, the site layout may have changed.";
      }
      li.textContent = text;
      if (s?.outline) {
        const b = document.createElement("button");
        b.type = "button";
        b.textContent = "Copy page layout";
        b.title = "Copies the page structure only (tags and attribute names), no message text.";
        b.addEventListener("click", () => void navigator.clipboard.writeText(s.outline!).then(() => show(`${NAMES[p]} layout copied. Paste it to Claude.`, true)));
        li.append(" ", b);
      }
      li.className = !allowed || (s && s.turns === 0) ? "err" : "";
      return li;
    }),
  );
  $("sites").replaceChildren(...items);
  $("grant").hidden = !missing;
}

$("grant").addEventListener("click", async () => {
  const ok = await chrome.permissions.request({ origins: [...allOrigins(), "http://127.0.0.1/*", "http://localhost/*"] });
  show(ok ? "Access allowed. Reload your AI tabs." : "Access was not allowed.", ok);
  await refreshSites();
});
setInterval(() => {
  void refreshStatus();
  void refreshSites();
}, 3000);

$("save").addEventListener("click", () => void save().then(refreshVault));
$("vaultRefresh").addEventListener("click", () => void refreshVault());
$("vaultCheck").addEventListener("click", () => void checkVault());
$("vaultSave").addEventListener("click", () => void saveVault());
$("test").addEventListener("click", async () => {
  show("Testing…", true);
  const r = (await chrome.runtime.sendMessage({
    type: "test-connection",
    receiverUrl: $<HTMLInputElement>("receiverUrl").value.trim(),
    token: $<HTMLInputElement>("token").value.trim(),
  })) as { ok: boolean; error?: string };
  show(r.ok ? "Connected to Mindora." : r.error ?? "Failed.", r.ok);
});
$("retry").addEventListener("click", async () => {
  await chrome.runtime.sendMessage({ type: "flush" });
  await refreshStatus();
  await refreshSites();
  await refreshVault();
});
void load();
