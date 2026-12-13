using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Mindora.App;
using Mindora.Core.Conversations;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Operations;

namespace Mindora.Tests.Integration;

public static class Payloads
{
    public static CapturePayload Conversation(string id = "conv-1", string answer = "Use a durable SQLite job table with leases. Claim jobs inside an immediate transaction, renew leases, and on restart return expired leases to pending so nothing is lost.\n\n```csharp\nvar job = store.ClaimNext(owner, lease);\n```\n\n- Leases fence stale workers\n- Retries use exponential backoff") => new()
    {
        Provider = "chatgpt", ConversationId = id, Url = $"https://chatgpt.com/c/{id}", Title = "Durable job queue design", Browser = "test",
        Turns =
        [
            new CapturedTurn { Index = 0, Role = "user", Text = "How should I design a durable job queue for my .NET worker so jobs survive restarts?" },
            new CapturedTurn
            {
                Index = 0, Role = "assistant", Text = answer,
                CodeBlocks = [new CodeBlock("csharp", "var job = store.ClaimNext(owner, lease);")],
                Links = [new LinkRef("SQLite docs", "https://sqlite.org/lang_transaction.html")],
                Attachments = [new AttachmentRef("queue-diagram.png", "image", null)]
            }
        ]
    };
}

public class CaptureServiceTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public void Repeated_dom_events_do_not_create_duplicate_turns()
    {
        var cs = _env.Get<CaptureService>();
        var r1 = cs.Receive(Payloads.Conversation());
        var r2 = cs.Receive(Payloads.Conversation());
        var r3 = cs.Receive(Payloads.Conversation());
        Assert.Equal(2, r1.Stored);
        Assert.Equal(0, r2.Stored);
        Assert.Equal(2, r3.Duplicates);
        using var c = _env.Get<Store>().Db.Open();
        Assert.Equal(2, Db.Scalar<int>(c, "SELECT COUNT(*) FROM captures"));
    }

    [Fact]
    public void Incomplete_streaming_turns_are_not_stored_until_complete()
    {
        var cs = _env.Get<CaptureService>();
        var p = Payloads.Conversation();
        var streaming = p with { Turns = [p.Turns[0], p.Turns[1] with { Text = "Use a durable", Complete = false }] };
        var r = cs.Receive(streaming);
        Assert.Equal(1, r.Stored);
        Assert.Equal(1, r.Incomplete);
        var done = cs.Receive(p);
        Assert.Equal(1, done.Stored);
        Assert.Equal(2, cs.CurrentTurns("chatgpt", "conv-1").Count);
    }

    [Fact]
    public void Regenerated_response_is_versioned_and_previous_kept()
    {
        var cs = _env.Get<CaptureService>();
        cs.Receive(Payloads.Conversation());
        var r = cs.Receive(Payloads.Conversation(answer: "A different regenerated answer: use a message broker with persistent queues and acknowledgements so that restarts lose nothing."));
        Assert.Equal(1, r.Revised);
        var turns = cs.CurrentTurns("chatgpt", "conv-1");
        Assert.Contains("message broker", turns.Single(t => t.Role == "assistant").Text);
        Assert.Equal(2, turns.Single(t => t.Role == "assistant").Version);
    }

    [Fact]
    public void Capture_schedules_settle_job_in_durable_queue()
    {
        _env.Get<CaptureService>().Receive(Payloads.Conversation());
        Assert.Equal(1, _env.Get<Store>().JobCounts()["pending"]);
    }
}

public sealed class ReceiverFixture : IAsyncDisposable
{
    public TestEnv Env { get; }
    public WebApplication App { get; }
    public HttpClient Client { get; }
    public string Token { get; }

    private ReceiverFixture(TestEnv env, WebApplication app, string token)
    {
        Env = env;
        App = app;
        Client = app.GetTestClient();
        Token = token;
    }

    public static async Task<ReceiverFixture> StartAsync(Action<Dictionary<string, string?>>? cfg = null, bool realOllamaAndQdrant = false, Mindora.Core.IChatModel? chat = null)
    {
        var env = new TestEnv(cfg, chat: chat, realOllamaAndQdrant: realOllamaAndQdrant);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(env.Get<Mindora.Core.Options.MindoraOptions>());
        builder.Services.AddSingleton(env.Get<SecretStore>());
        builder.Services.AddSingleton(env.Get<Store>());
        builder.Services.AddSingleton(env.Get<CaptureService>());
        builder.Services.AddSingleton(env.Get<Mindora.Infrastructure.Ingestion.ExternalRecords>());
        builder.Services.AddSingleton(env.Get<Mindora.Infrastructure.Ingestion.AttachmentInbox>());
        builder.Services.AddSingleton(env.Get<Mindora.Infrastructure.Email.EmailRegistry>());
        builder.Services.AddSingleton(env.Get<Mindora.Core.Retrieval.QueryEngine>());
        var app = builder.Build();
        app.MapReceiver();
        await app.StartAsync();
        return new ReceiverFixture(env, app, env.Get<SecretStore>().Get(Receiver.TokenSecretName)!);
    }

    public HttpRequestMessage Post(object? body, string? token, string? origin = "chrome-extension://abcdefghijklmnop", string contentType = "application/json")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/captures")
        {
            Content = new StringContent(body is string s ? s : System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, contentType)
        };
        if (token is not null) req.Headers.Authorization = new("Bearer", token);
        if (origin is not null) req.Headers.Add("Origin", origin);
        return req;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Env.Dispose();
    }
}

public class ReceiverSecurityTests
{
    [Fact]
    public async Task Valid_authenticated_extension_request_is_accepted()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var r = await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("\"stored\":2", await r.Content.ReadAsStringAsync());
        Assert.Equal("chrome-extension://abcdefghijklmnop", r.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Missing_or_wrong_token_is_unauthorized()
    {
        await using var f = await ReceiverFixture.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), "wrong-token"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token + "x"))).StatusCode);
    }

    [Fact]
    public async Task Web_page_origins_are_rejected_even_with_valid_token()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var r = await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token, origin: "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        r = await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token, origin: "https://chatgpt.com"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Allow_list_restricts_to_configured_extension_ids()
    {
        await using var f = await ReceiverFixture.StartAsync(c => c["Mindora:Receiver:AllowedOrigins:0"] = "chrome-extension://allowedid");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token, origin: "chrome-extension://otherid"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token, origin: "chrome-extension://allowedid"))).StatusCode);
    }

    [Fact]
    public async Task Oversized_payload_is_rejected()
    {
        await using var f = await ReceiverFixture.StartAsync(c => c["Mindora:Receiver:MaxPayloadBytes"] = "10000");
        var big = Payloads.Conversation(answer: new string('a', 20_000));
        var r = await f.Client.SendAsync(f.Post(big, f.Token));
        Assert.Equal((HttpStatusCode)413, r.StatusCode);
    }

    [Fact]
    public async Task Invalid_json_wrong_content_type_and_invalid_schema_are_rejected()
    {
        await using var f = await ReceiverFixture.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.SendAsync(f.Post("{not json", f.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await f.Client.SendAsync(f.Post(Payloads.Conversation(), f.Token, contentType: "text/plain"))).StatusCode);
        var bad = Payloads.Conversation() with { Url = "https://attacker.example/c/1" };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await f.Client.SendAsync(f.Post(bad, f.Token))).StatusCode);
        var traversal = Payloads.Conversation() with { ConversationId = "../../etc" };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await f.Client.SendAsync(f.Post(traversal, f.Token))).StatusCode);
    }

    [Fact]
    public async Task Health_endpoint_needs_no_token_but_reveals_nothing_sensitive()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var r = await f.Client.GetAsync("/v1/health");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain(f.Token, body);
        Assert.DoesNotContain("portfolio", body);
    }

    [Fact]
    public async Task Rejections_are_audited()
    {
        await using var f = await ReceiverFixture.StartAsync();
        await f.Client.SendAsync(f.Post(Payloads.Conversation(), "bad"));
        Assert.Contains(f.Env.Get<Store>().RecentAudit(10), a => a.Event == "receiver.rejected");
    }

    [Fact]
    public void Origin_policy_unit()
    {
        var o = new Mindora.Core.Options.ReceiverOptions();
        Assert.True(Receiver.OriginAllowed("moz-extension://1234-uuid", o));
        Assert.False(Receiver.OriginAllowed("http://localhost:3000", o));
        Assert.False(Receiver.OriginAllowed("null", o));
    }
}
