using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Mindora.Core.Conversations;
using Mindora.Core.Options;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Operations;

namespace Mindora.App;

/// <summary>
/// Local capture receiver (SRS 13): loopback-only, bearer-token authentication (constant-time compare),
/// extension-origin allow-list, JSON content type, payload size limit and schema validation.
/// </summary>
public static class Receiver
{
    public const string TokenSecretName = "receiver-token";

    public static void MapReceiver(this WebApplication app)
    {
        var o = app.Services.GetRequiredService<MindoraOptions>();
        var secrets = app.Services.GetRequiredService<SecretStore>();
        var token = secrets.GetOrCreate(TokenSecretName, SecretStore.NewToken);
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var store = app.Services.GetRequiredService<Store>();

        app.Use(async (ctx, next) =>
        {
            // Defence in depth: refuse anything not from the loopback interface.
            if (ctx.Connection.RemoteIpAddress is { } ip && !System.Net.IPAddress.IsLoopback(ip))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var origin = ctx.Request.Headers.Origin.ToString();
            // MCP for the owner's AI clients ("mindora mcp" bridges stdio to it): no token, by the owner's decision, so it is
            // closed to everything but local programs: loopback only (above), no browser (a page always sends Origin), and
            // the Host must be the loopback address itself (a rebound DNS name is refused).
            if (ctx.Request.Path.StartsWithSegments("/v1/mcp"))
            {
                var host = ctx.Request.Host.Host;
                if (origin.Length > 0 || !(host is "127.0.0.1" or "localhost" or "[::1]" or "::1"))
                {
                    store.Audit("receiver.rejected", ctx.Request.Path, new { reason = origin.Length > 0 ? "mcp origin" : "mcp host" });
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next();
                return;
            }
            if (origin.Length > 0 && !OriginAllowed(origin, o.Receiver))
            {
                store.Audit("receiver.rejected", origin, new { reason = "origin" });
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "origin not allowed" });
                return;
            }
            if (origin.Length > 0)
            {
                ctx.Response.Headers.AccessControlAllowOrigin = origin;
                ctx.Response.Headers.Vary = "Origin";
                ctx.Response.Headers.AccessControlAllowHeaders = "authorization, content-type, x-mindora-provider, x-mindora-sha256, x-mindora-name, x-mindora-conversation";
                ctx.Response.Headers.AccessControlAllowMethods = "GET, POST";
                if (HttpMethods.IsOptions(ctx.Request.Method)) { ctx.Response.StatusCode = 204; return; }
            }
            if (ctx.Request.Path.StartsWithSegments("/v1/health")) { await next(); return; }
            var auth = ctx.Request.Headers.Authorization.ToString();
            var presented = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(auth[7..].Trim()) : [];
            if (presented.Length != tokenBytes.Length || !CryptographicOperations.FixedTimeEquals(presented, tokenBytes))
            {
                store.Audit("receiver.rejected", ctx.Request.Path, new { reason = "auth" });
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" });
                return;
            }
            await next();
        });

        app.MapGet("/v1/health", () => Results.Ok(new { status = "ok", service = "mindora", version = 1 }));

        // Readiness (2026-12-13): HEALTHY / DEGRADED / STARTING / FAILED from real checks, not from the process existing.
        // 200 for HEALTHY and DEGRADED (MCP works; meaning search may be lexical-only), 503 for STARTING and FAILED.
        app.MapGet("/v1/health/ready", async (CancellationToken ct) =>
        {
            var r = await Readiness.CheckAsync(app.Services, ct);
            return Results.Json(r, statusCode: r.State is "HEALTHY" or "DEGRADED" ? 200 : 503);
        });

        // MCP (JSON-RPC over HTTP POST, one message per request, JSON reply). One server for every client.
        var mcp = new McpServer(app.Services.GetRequiredService<Mindora.Core.Retrieval.QueryEngine>(), store, o, app.Services.GetService<RetrievalTools>());
        app.MapPost("/v1/mcp", async (HttpContext ctx) =>
        {
            if (ctx.Request.ContentLength > 1_000_000) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (body.Length > 1_000_000) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var reply = await mcp.HandleAsync(body, ctx.RequestAborted);
            return reply is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Text(reply.ToJsonString(), "application/json", Encoding.UTF8);
        });
        app.MapGet("/v1/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));

        app.MapPost("/v1/captures", async (HttpContext ctx, CaptureService captures) =>
        {
            var max = o.Receiver.MaxPayloadBytes;
            if (ctx.Request.ContentLength is > 0 and var len && len > max)
                return Results.Json(new { error = "payload too large" }, statusCode: 413);
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = max;
            if (!(ctx.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "content-type must be application/json" }, statusCode: 415);
            CapturePayload? payload;
            try
            {
                using var limited = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    if (limited.Length + read > max) return Results.Json(new { error = "payload too large" }, statusCode: 413);
                    limited.Write(buffer, 0, read);
                }
                limited.Position = 0;
                payload = await JsonSerializer.DeserializeAsync<CapturePayload>(limited, JsonOpts, ctx.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "invalid json" }, statusCode: 400);
            }
            catch (BadHttpRequestException)
            {
                return Results.Json(new { error = "payload too large" }, statusCode: 413);
            }
            if (payload is null) return Results.Json(new { error = "empty payload" }, statusCode: 400);
            var result = captures.Receive(payload);
            return result.Error is not null
                ? Results.Json(new { error = result.Error }, statusCode: 422)
                : Results.Ok(new { received = result.Received, stored = result.Stored, duplicates = result.Duplicates, revised = result.Revised, incomplete = result.Incomplete });
        });

        // Normalized external records (n8n: mail, messages, forms). Same token and checks as captures; the record goes
        // through the same ingestion, indexing, extraction and reconciliation as everything else.
        app.MapPost("/v1/records", async (HttpContext ctx, Mindora.Infrastructure.Ingestion.ExternalRecords records) =>
        {
            var max = o.Receiver.MaxPayloadBytes;
            if (ctx.Request.ContentLength is > 0 and var len && len > max)
                return Results.Json(new { error = "payload too large" }, statusCode: 413);
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = max;
            if (!(ctx.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "content-type must be application/json" }, statusCode: 415);
            Mindora.Infrastructure.Ingestion.ExternalRecord? record;
            try { record = await JsonSerializer.DeserializeAsync<Mindora.Infrastructure.Ingestion.ExternalRecord>(ctx.Request.Body, JsonOpts, ctx.RequestAborted); }
            catch (JsonException) { return Results.Json(new { error = "invalid json" }, statusCode: 400); }
            catch (BadHttpRequestException) { return Results.Json(new { error = "payload too large" }, statusCode: 413); }
            if (record is null) return Results.Json(new { error = "empty payload" }, statusCode: 400);
            var r = await records.ReceiveAsync(record, ctx.RequestAborted);
            if (!r.Ok) return Results.Json(new { error = r.Error, outcome = r.Outcome }, statusCode: r.Outcome == "rejected" ? 422 : 500);
            return Results.Ok(new { outcome = r.Outcome, note = r.NotePath, revision = r.Revision, source = r.SourceIdentity });
        });

        // Email Intelligence 1.1: n8n delivers normalized mail here and carries out Mindora's label/draft decisions. Off until enabled.
        Mindora.Infrastructure.Email.EmailRegistry? Mail(HttpContext ctx) => o.Email.Enabled ? ctx.RequestServices.GetRequiredService<Mindora.Infrastructure.Email.EmailRegistry>() : null;
        IResult MailOff() => Results.Json(new { error = "email intake is disabled (Mindora:Email:Enabled=false)" }, statusCode: 503);
        app.MapPost("/v1/email/messages", async (HttpContext ctx) =>
        {
            if (Mail(ctx) is not { } mail) return MailOff();
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = o.Receiver.MaxPayloadBytes * 4;
            EmailBatch? b;
            try { b = await JsonSerializer.DeserializeAsync<EmailBatch>(ctx.Request.Body, JsonOpts, ctx.RequestAborted); }
            catch (JsonException) { return Results.Json(new { error = "invalid json" }, statusCode: 400); }
            catch (BadHttpRequestException) { return Results.Json(new { error = "payload too large" }, statusCode: 413); }
            if (b is null || string.IsNullOrWhiteSpace(b.AccountId) || b.Provider is not ("gmail" or "outlook" or "test"))
                return Results.Json(new { error = "accountId and provider (gmail, outlook) are required" }, statusCode: 400);
            var list = b.Messages ?? [];
            if (list.Count > o.Email.MaxBatch) return Results.Json(new { error = $"at most {o.Email.MaxBatch} messages per call" }, statusCode: 413);
            try
            {
                var (results, advanced) = mail.Intake(b.AccountId, b.Provider, list, b.CheckpointAt, b.Cursor);
                return Results.Json(new { accepted = results.Count(r => r.Outcome.StartsWith("accepted")), duplicates = results.Count(r => r.Outcome == "duplicate"),
                    rejected = results.Count(r => r.Outcome == "rejected"), checkpointAdvanced = advanced, results }, statusCode: 202);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Results.Json(new { error = e.Message }, statusCode: 409); }
        });
        app.MapGet("/v1/email/checkpoint", (HttpContext ctx, string account) =>
            Mail(ctx) is { } mail ? Results.Ok(mail.Checkpoint(account, o.Email.ReconcileOverlapDays)) : MailOff());
        app.MapPost("/v1/email/sync-result", async (HttpContext ctx) =>
        {
            if (Mail(ctx) is not { } mail) return MailOff();
            var s = await JsonSerializer.DeserializeAsync<EmailSyncReport>(ctx.Request.Body, JsonOpts, ctx.RequestAborted);
            if (s is null || string.IsNullOrWhiteSpace(s.AccountId)) return Results.Json(new { error = "accountId required" }, statusCode: 400);
            mail.SyncResult(s.AccountId, s.Provider ?? "gmail", s.Status ?? "failed", s.Error);
            return Results.Ok(new { ok = true });
        });
        app.MapGet("/v1/email/actions", (HttpContext ctx, string kind, int? limit, string? account) =>
            Mail(ctx) is not { } mail ? MailOff() : kind is not ("label" or "draft") ? Results.Json(new { error = "kind must be label or draft" }, statusCode: 400)
            : Results.Ok(new { actions = mail.ClaimActions(kind, Math.Clamp(limit ?? 20, 1, 100), account).Select(a => new { a.Id, a.EmailId, a.Kind, a.IdempotencyKey, payload = JsonDocument.Parse(a.PayloadJson).RootElement, a.Attempts }) }));
        app.MapPost("/v1/email/actions/{id:long}/result", async (HttpContext ctx, long id) =>
        {
            if (Mail(ctx) is not { } mail) return MailOff();
            var r = await JsonSerializer.DeserializeAsync<EmailActionReport>(ctx.Request.Body, JsonOpts, ctx.RequestAborted);
            if (r is null) return Results.Json(new { error = "empty payload" }, statusCode: 400);
            var outcome = mail.CompleteAction(id, r.Ok, r.ProviderResult, r.Error);
            return outcome == "unknown" ? Results.NotFound(new { error = "no such action" }) : Results.Ok(new { outcome });
        });
        app.MapGet("/v1/email/status", (HttpContext ctx) => Mail(ctx) is { } mail ? Results.Ok(mail.Status()) : MailOff());
        app.MapPost("/v1/email/{id:long}/reprocess", (HttpContext ctx, long id, bool? clearSecurity) =>
            Mail(ctx) is not { } mail ? MailOff() : mail.Reprocess(id, clearSecurity == true) ? Results.Ok(new { queued = true }) : Results.NotFound(new { error = "no such email" }));

        // Files the owner attached to a chat, sent by the extension from the drop or file-picker event (the chat page never
        // gives them back). The body is the file; the headers say which chat it belongs to. An empty body with a
        // conversation id links a file sent earlier, when the chat had no id yet.
        app.MapPost("/v1/attachments", async (HttpContext ctx, Mindora.Infrastructure.Ingestion.AttachmentInbox inbox) =>
        {
            var max = Mindora.Infrastructure.Ingestion.AttachmentInbox.MaxBytes;
            if (ctx.Request.ContentLength is > 0 and var len && len > max)
                return Results.Json(new { error = "file too large" }, statusCode: 413);
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = max;
            string? H(string k) => ctx.Request.Headers.TryGetValue(k, out var v) && v.Count > 0 && v[0] is { Length: > 0 } x ? x : null;
            var provider = H("X-Mindora-Provider");
            var sha = H("X-Mindora-Sha256");
            var conversation = H("X-Mindora-Conversation");
            string? name;
            try { name = H("X-Mindora-Name") is { } n ? Uri.UnescapeDataString(n) : null; }
            catch (UriFormatException) { return Results.Json(new { error = "invalid file name" }, statusCode: 422); }
            if (Mindora.Infrastructure.Ingestion.AttachmentInbox.Validate(provider, sha, conversation, name) is { } bad)
                return Results.Json(new { error = bad }, statusCode: 422);
            byte[] bytes;
            try
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                bytes = ms.ToArray();
            }
            catch (BadHttpRequestException) { return Results.Json(new { error = "file too large" }, statusCode: 413); }
            Mindora.Infrastructure.Ingestion.UploadResult r;
            if (bytes.Length > 0)
            {
                if (name is null) return Results.Json(new { error = "X-Mindora-Name is required with a file" }, statusCode: 422);
                r = await inbox.ReceiveAsync(provider!, sha!, name, conversation, bytes, ctx.RequestAborted);
            }
            else if (conversation is not null) r = await inbox.LinkAsync(provider!, sha!, conversation, ctx.RequestAborted);
            else return Results.Json(new { error = "send a file, or a conversation id to link one" }, statusCode: 422);
            var status = r.Outcome switch { "rejected" => 422, "unknown" => 404, "failed" => 500, _ => 200 };
            return Results.Json(new { outcome = r.Outcome, sha256 = r.Sha256, file = r.FilePath, note = r.NotePath, offer = r.OfferNotePath, error = r.Error }, statusCode: status);
        });
        app.MapVaultSettings();
    }

    /// <summary>
    /// Vault settings for the browser extension (token and extension origin required, like captures). The extension only
    /// asks; this worker checks the folder read-only and, on save, writes VaultPath to config.json. No file listing or
    /// file content is ever returned: only the path, yes/no checks and a count of Markdown notes.
    /// </summary>
    private static void MapVaultSettings(this WebApplication app)
    {
        var o = app.Services.GetRequiredService<MindoraOptions>();
        var vault = new VaultSettings(o, app.Services.GetRequiredService<Store>());

        app.MapGet("/v1/vault", () => Results.Ok(vault.Status()));

        app.MapPost("/v1/vault/check", async (HttpContext ctx) =>
        {
            var (path, error) = await ReadPathAsync(ctx);
            return error ?? Results.Ok(vault.Check(path));
        });

        app.MapPost("/v1/vault", async (HttpContext ctx) =>
        {
            var (path, error) = await ReadPathAsync(ctx);
            if (error is not null) return error;
            var (check, saved, restart, backup) = vault.Configure(path);
            return saved
                ? Results.Ok(new { saved, restartRequired = restart, check, environmentOverride = vault.Status().EnvironmentOverride, backup = backup is null ? null : Path.GetFileName(backup) })
                : Results.Json(new { saved, restartRequired = false, check }, statusCode: 422);
        });
    }

    private static async Task<(string? Path, IResult? Error)> ReadPathAsync(HttpContext ctx)
    {
        if (!(ctx.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return (null, Results.Json(new { error = "content-type must be application/json" }, statusCode: 415));
        if (ctx.Request.ContentLength is > 4096) return (null, Results.Json(new { error = "payload too large" }, statusCode: 413));
        try
        {
            var body = await JsonSerializer.DeserializeAsync<VaultPathRequest>(ctx.Request.Body, JsonOpts, ctx.RequestAborted);
            return (body?.Path, null);
        }
        catch (JsonException)
        {
            return (null, Results.Json(new { error = "invalid json" }, statusCode: 400));
        }
    }

    private sealed record VaultPathRequest(string? Path);

    public static bool OriginAllowed(string origin, ReceiverOptions o)
    {
        if (o.AllowedOrigins.Count > 0) return o.AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);
        // Without an explicit list only browser-extension origins are accepted; web pages are always refused.
        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
               || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase)
               || origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase); // Edge legacy form
    }

    public static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true, MaxDepth = 32 };
}

internal sealed record EmailBatch(string AccountId, string Provider, string? CheckpointAt, string? Cursor, List<Mindora.Core.Email.EmailMessage>? Messages);
internal sealed record EmailSyncReport(string AccountId, string? Provider, string? Status, string? Error);
internal sealed record EmailActionReport(bool Ok, string? ProviderResult, string? Error);
