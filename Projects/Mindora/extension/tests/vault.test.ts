import { describeCheck, vaultRequest, type VaultCheck } from "../src/vault";

const check = (over: Partial<VaultCheck> = {}): VaultCheck => ({
  path: "C:\\portfolio", ok: true, exists: true, readable: true, obsidianFolder: true, markdownFiles: 650, countIncomplete: false, problems: [], warnings: [], ...over,
});

function fakeFetch(status: number, body: unknown, calls: { url: string; init?: RequestInit }[] = []): typeof fetch {
  return (async (url: string, init?: RequestInit) => {
    calls.push({ url, init });
    return new Response(typeof body === "string" ? body : JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
  }) as unknown as typeof fetch;
}

describe("vault client", () => {
  it("asks the loopback receiver with the pairing token", async () => {
    const calls: { url: string; init?: RequestInit }[] = [];
    const r = await vaultRequest("http://127.0.0.1:47821", "tok", "/v1/vault/check", { path: "C:\\portfolio" }, fakeFetch(200, check(), calls));
    expect(r).toEqual({ ok: true, data: check() });
    expect(calls[0].url).toBe("http://127.0.0.1:47821/v1/vault/check");
    expect(calls[0].init?.method).toBe("POST");
    expect((calls[0].init?.headers as Record<string, string>).authorization).toBe("Bearer tok");
    expect(JSON.parse(calls[0].init?.body as string)).toEqual({ path: "C:\\portfolio" });
  });

  it("uses GET for the status", async () => {
    const calls: { url: string; init?: RequestInit }[] = [];
    await vaultRequest("http://localhost:47821", "tok", "/v1/vault", undefined, fakeFetch(200, {}, calls));
    expect(calls[0].init?.method).toBe("GET");
    expect(calls[0].init?.body).toBeUndefined();
  });

  it("never sends to a non-loopback address and needs a token", async () => {
    const calls: { url: string }[] = [];
    expect(await vaultRequest("https://example.com", "tok", "/v1/vault", undefined, fakeFetch(200, {}, calls))).toMatchObject({ ok: false });
    expect(await vaultRequest("http://127.0.0.1:47821", "", "/v1/vault", undefined, fakeFetch(200, {}, calls))).toMatchObject({ ok: false, error: expect.stringContaining("pairing token") });
    expect(await vaultRequest("not a url", "tok", "/v1/vault", undefined, fakeFetch(200, {}, calls))).toMatchObject({ ok: false });
    expect(calls).toHaveLength(0);
  });

  it("explains refusals and unreachable runtimes", async () => {
    expect(await vaultRequest("http://127.0.0.1:1", "tok", "/v1/vault", undefined, fakeFetch(401, { error: "unauthorized" }))).toMatchObject({ ok: false, error: expect.stringContaining("mindora pair") });
    expect(await vaultRequest("http://127.0.0.1:1", "tok", "/v1/vault", undefined, fakeFetch(403, { error: "origin" }))).toMatchObject({ ok: false, error: expect.stringContaining("origin") });
    expect(await vaultRequest("http://127.0.0.1:1", "tok", "/v1/vault", undefined, fakeFetch(404, ""))).toMatchObject({ ok: false, error: expect.stringContaining("update Mindora") });
    const down = (async () => { throw new TypeError("Failed to fetch"); }) as unknown as typeof fetch;
    expect(await vaultRequest("http://127.0.0.1:1", "tok", "/v1/vault", undefined, down)).toMatchObject({ ok: false, error: expect.stringContaining("not running") });
  });

  it("passes a refused folder (422) through so the reason can be shown", async () => {
    const refused = { saved: false, restartRequired: false, check: check({ ok: false, exists: false, problems: ["The folder does not exist"] }) };
    expect(await vaultRequest("http://127.0.0.1:47821", "tok", "/v1/vault", { path: "Z:\\x" }, fakeFetch(422, refused))).toEqual({ ok: true, data: refused });
  });

  it("describes checks in one line", () => {
    expect(describeCheck(check())).toBe("Obsidian vault found, 650 Markdown note(s).");
    expect(describeCheck(check({ obsidianFolder: false, markdownFiles: 3, countIncomplete: true }))).toContain("3+ Markdown note(s) (no .obsidian folder)");
    expect(describeCheck(check({ ok: false, problems: ["The folder does not exist"] }))).toBe("The folder does not exist");
  });
});
