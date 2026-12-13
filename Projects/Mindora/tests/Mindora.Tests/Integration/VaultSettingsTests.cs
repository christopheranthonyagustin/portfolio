using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Operations;
using Xunit;

namespace Mindora.Tests.Integration;

/// <summary>Vault settings used by the browser extension: read-only checks, config.json update, receiver security.</summary>
public class VaultSettingsTests
{
    private static Dictionary<string, string> Hashes(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    private static HttpRequestMessage Req(HttpMethod m, string url, string? token, object? body = null, string origin = "chrome-extension://abcdefghijklmnop")
    {
        var r = new HttpRequestMessage(m, url);
        if (body is not null) r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        r.Headers.Add("Origin", origin);
        return r;
    }

    [Fact]
    public void Inspect_accepts_an_obsidian_vault_and_writes_nothing()
    {
        using var env = new TestEnv();
        env.WriteNote("Projects/A.md", "---\ntags: [x]\naliases: [Alpha]\n---\n# A\n\nSee [[B]] and ![[img.png]].");
        env.WriteNote("B.md", "# B");
        Directory.CreateDirectory(Path.Combine(env.Vault, ".obsidian"));
        var before = Hashes(env.Vault);
        var c = VaultSettings.Inspect(env.Vault, env.Data);
        Assert.True(c.Ok, string.Join("; ", c.Problems));
        Assert.True(c.Exists && c.Readable && c.ObsidianFolder);
        Assert.Equal(2, c.MarkdownFiles);
        Assert.Empty(c.Warnings);
        Assert.Equal(before, Hashes(env.Vault));
        Assert.Single(Directory.EnumerateDirectories(env.Vault, "*", SearchOption.AllDirectories), d => d.EndsWith(".obsidian")); // no new folders
    }

    [Theory]
    [InlineData("", "No folder")]
    [InlineData("portfolio", "full path")]
    [InlineData(@"\\server\share\vault", "Network paths")]
    [InlineData(@"C:\", "whole drive")]
    [InlineData(@"Z:\definitely\missing\vault-9f3", "does not exist")]
    public void Inspect_rejects_unusable_paths_with_a_clear_reason(string path, string reason)
    {
        var c = VaultSettings.Inspect(path, @"C:\Users\x\AppData\Local\Mindora");
        Assert.False(c.Ok);
        Assert.Contains(c.Problems, p => p.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Inspect_rejects_system_data_and_non_vault_folders()
    {
        using var env = new TestEnv();
        Assert.False(VaultSettings.Inspect(Environment.GetFolderPath(Environment.SpecialFolder.Windows), env.Data).Ok);
        Assert.Contains(VaultSettings.Inspect(env.Data, env.Data).Problems, p => p.Contains("data folder"));
        var empty = Path.Combine(env.Root, "empty");
        Directory.CreateDirectory(empty);
        File.WriteAllText(Path.Combine(empty, "readme.txt"), "x");
        Assert.Contains(VaultSettings.Inspect(empty, env.Data).Problems, p => p.Contains("does not look like an Obsidian vault"));
        var file = Path.Combine(env.Root, "file.md");
        File.WriteAllText(file, "# x");
        Assert.Contains(VaultSettings.Inspect(file, env.Data).Problems, p => p.Contains("file, not a folder"));
        // Markdown without .obsidian is accepted with a warning.
        env.WriteNote("n.md", "# n");
        var plain = VaultSettings.Inspect(env.Vault, env.Data);
        Assert.True(plain.Ok);
        Assert.NotEmpty(plain.Warnings);
    }

    [Fact]
    public void Configure_writes_config_json_with_a_backup_and_keeps_other_settings()
    {
        using var env = new TestEnv();
        var other = Path.Combine(env.Root, "other-vault");
        Directory.CreateDirectory(Path.Combine(other, ".obsidian"));
        File.WriteAllText(Path.Combine(other, "Note.md"), "# Note\n\n[[Link]]");
        var cfg = Path.Combine(env.Data, "config.json");
        File.WriteAllText(cfg, """{ "Mindora": { "VaultPath": "C:\\old", "Receiver": { "Port": 47821 } } }""");
        var before = Hashes(other);

        var vs = new VaultSettings(env.Options, env.Get<Store>());
        var (check, saved, restart, backup) = vs.Configure(other);
        Assert.True(saved && check.Ok && restart);
        Assert.True(File.Exists(backup));
        var json = JsonDocument.Parse(File.ReadAllText(cfg)).RootElement.GetProperty("Mindora");
        Assert.Equal(other, json.GetProperty("VaultPath").GetString());
        Assert.Equal(47821, json.GetProperty("Receiver").GetProperty("Port").GetInt32());
        Assert.Equal(other, vs.ReadConfiguredPath());
        Assert.True(vs.Status().RestartRequired);
        Assert.Equal(before, Hashes(other));
        Assert.Contains(env.Get<Store>().RecentAudit(5), a => a.Event == "vault.configured");

        // An invalid folder changes nothing.
        var text = File.ReadAllText(cfg);
        Assert.False(vs.Configure(Path.Combine(env.Root, "missing")).Saved);
        Assert.Equal(text, File.ReadAllText(cfg));
    }

    [Fact]
    public async Task Receiver_vault_endpoints_need_the_token_and_an_extension_origin()
    {
        await using var f = await ReceiverFixture.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(Req(HttpMethod.Get, "/v1/vault", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(Req(HttpMethod.Post, "/v1/vault", "bad", new { path = f.Env.Vault }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendAsync(Req(HttpMethod.Get, "/v1/vault", f.Token, origin: "https://evil.example"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendAsync(Req(HttpMethod.Post, "/v1/vault", f.Token, new { path = f.Env.Vault }, origin: "http://localhost:3000"))).StatusCode);
    }

    [Fact]
    public async Task Receiver_reports_checks_and_saves_the_vault()
    {
        await using var f = await ReceiverFixture.StartAsync();
        f.Env.WriteNote("Home.md", "# Home");
        Directory.CreateDirectory(Path.Combine(f.Env.Vault, ".obsidian"));
        var before = Hashes(f.Env.Vault);

        var status = await (await f.Client.SendAsync(Req(HttpMethod.Get, "/v1/vault", f.Token))).Content.ReadFromJsonAsync<JsonElement>();
        var active = status.GetProperty("active");
        Assert.True(active.GetProperty("ok").GetBoolean());
        Assert.Equal(Path.GetFullPath(f.Env.Vault).TrimEnd('\\'), active.GetProperty("path").GetString());
        Assert.False(status.GetProperty("restartRequired").GetBoolean());

        var bad = await f.Client.SendAsync(Req(HttpMethod.Post, "/v1/vault/check", f.Token, new { path = @"Z:\nope\vault-x1" }));
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        Assert.False((await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean());

        var refused = await f.Client.SendAsync(Req(HttpMethod.Post, "/v1/vault", f.Token, new { path = "relative" }));
        Assert.Equal((HttpStatusCode)422, refused.StatusCode);
        Assert.False(File.Exists(Path.Combine(f.Env.Data, "config.json")));

        var saved = await f.Client.SendAsync(Req(HttpMethod.Post, "/v1/vault", f.Token, new { path = f.Env.Vault }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("saved").GetBoolean());
        Assert.False(body.GetProperty("restartRequired").GetBoolean()); // same folder as the running worker
        Assert.True(File.Exists(Path.Combine(f.Env.Data, "config.json")));
        Assert.Equal(before, Hashes(f.Env.Vault));

        var plain = new HttpRequestMessage(HttpMethod.Post, "/v1/vault") { Content = new StringContent("{}", Encoding.UTF8, "text/plain") };
        plain.Headers.Authorization = new("Bearer", f.Token);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await f.Client.SendAsync(plain)).StatusCode);
    }
}
