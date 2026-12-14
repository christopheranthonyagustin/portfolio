using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Mindora.App;
using Mindora.Core.Model;
using Mindora.Core.Observability;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

/// <summary>Optional OpenTelemetry tracing for Arize Phoenix (2026-12-14): off by default, loopback only, no content unless
/// asked for, redacted, never changes an answer, never blocks a query when the collector is down.</summary>
[Collection(ObservabilityTests.Name)]
public class ObservabilityTests
{
    public const string Name = "observability (global ActivitySource state)";

    private static readonly ActivitySource TestSource = new("Mindora.Tests.Observability");

    private static RetrievedChunk Ev(long id, string text, string title, string uri) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title, SourceUri = uri, Kind = SourceKind.VaultNote, Status = EvidenceStatus.Unverified, Score = 0.8 };

    private static readonly RetrievedChunk Policy = Ev(1,
        "All Orion employees may access the corporate VPN from personal devices.\n\nException: contractors may access the VPN only with written approval from the security officer, and never from personal devices.",
        "Orion remote access policy", "file:projects/orion/access-policy.md");
    private static readonly RetrievedChunk Kickoff = Ev(2, "The Orion kickoff meeting is scheduled for 2026-03-01.", "Orion kickoff notes", "file:projects/orion/kickoff-notes.md");

    private const string Question = "Can contractors access the Orion VPN from personal devices?";
    private const string GoodDraft = "No. Contractors may access the VPN only with written approval from the security officer, and never from personal devices [1].";
    private const string WrongDraft = "Contractors can access the Orion VPN from personal devices only with written approval from the security officer [1].";

    private static QueryEngine Engine(Func<string, string, string> respond, params RetrievedChunk[] evidence) =>
        new(new ScriptedRetriever(_ => [.. evidence]), new FakeChat(respond), new RetrievalOptions(), new AgenticOptions());

    /// <summary>Collects the Mindora spans of one test only (spans are filtered by the test's own trace id).</summary>
    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener listener;
        private readonly ConcurrentBag<Activity> spans = new();
        public Activity Parent { get; }
        public Capture()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name is MindoraTelemetry.SourceName or "Mindora.Tests.Observability",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => spans.Add(a),
            };
            ActivitySource.AddActivityListener(listener);
            Parent = TestSource.StartActivity("test")!;
        }
        public List<Activity> Spans => spans.Where(a => a.TraceId == Parent.TraceId && a.Source.Name == MindoraTelemetry.SourceName).ToList();
        public Activity One(string name) => Assert.Single(Spans, a => a.DisplayName == name);
        public void Dispose() { Parent.Dispose(); listener.Dispose(); MindoraTelemetry.CaptureContent = false; }
    }

    [Fact]
    public void Tracing_is_disabled_by_default()
    {
        var o = new MindoraOptions();
        Assert.False(o.Observability.Enabled);
        Assert.False(o.Observability.CaptureContent);
        Assert.Equal("http://127.0.0.1:6006/v1/traces", o.Observability.OtlpEndpoint);
        Assert.Null(Tracing.Start(o.Observability));
        Assert.False(MindoraTelemetry.Active);
        Assert.Null(MindoraTelemetry.Start("mindora.query", MindoraTelemetry.Chain));
    }

    [Fact]
    public async Task Without_a_listener_a_query_creates_no_spans_and_answers_normally()
    {
        var answer = await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);
        Assert.True(answer.GroundingValidated);
        Assert.Null(Activity.Current);
    }

    [Theory]
    [InlineData("http://example.com/v1/traces")]
    [InlineData("http://10.0.0.5:6006/v1/traces")]
    [InlineData("https://phoenix.example.org/v1/traces")]
    [InlineData("ftp://127.0.0.1/v1/traces")]
    [InlineData("http://user:pass@127.0.0.1:6006/v1/traces")]
    [InlineData("not a url")]
    public void Only_a_loopback_endpoint_enables_tracing(string endpoint)
    {
        string? warning = null;
        Assert.Null(Tracing.Start(new ObservabilityOptions { Enabled = true, OtlpEndpoint = endpoint }, m => warning = m));
        Assert.Contains("stays off", warning);
    }

    [Theory]
    [InlineData("http://127.0.0.1:6006/v1/traces")]
    [InlineData("http://localhost:6006/v1/traces")]
    [InlineData("http://[::1]:6006/v1/traces")]
    public void Loopback_endpoints_are_accepted(string endpoint) => Assert.True(Tracing.IsLoopbackEndpoint(endpoint, out _));

    [Fact]
    public async Task Enabled_tracing_records_a_span_hierarchy_under_one_query()
    {
        using var cap = new Capture();
        var answer = await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);
        Assert.True(answer.GroundingValidated);

        var root = cap.One("mindora.query");
        Assert.Equal(cap.Parent.SpanId, root.ParentSpanId);
        foreach (var name in new[] { "mindora.route", "mindora.retrieve", "mindora.context", "mindora.answer", "mindora.response" })
            Assert.Equal(root.SpanId, cap.One(name).ParentSpanId);
        var answerSpan = cap.One("mindora.answer");
        Assert.Equal(answerSpan.SpanId, cap.One("mindora.llm.generate").ParentSpanId);
        Assert.Equal(answerSpan.SpanId, Assert.Single(cap.Spans, a => a.DisplayName == "mindora.claim_gate").ParentSpanId);
        // Correlation: every span shares the trace id, which is also the query id on the root span.
        Assert.All(cap.Spans, s => Assert.Equal(root.TraceId, s.TraceId));
        Assert.Equal(root.TraceId.ToString(), root.GetTagItem("mindora.query.id"));
    }

    [Fact]
    public async Task Spans_carry_openinference_and_mindora_attributes()
    {
        using var cap = new Capture();
        await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);

        var root = cap.One("mindora.query");
        Assert.Equal("CHAIN", root.GetTagItem("openinference.span.kind"));
        Assert.Equal(true, root.GetTagItem("mindora.answer.grounding_validated"));
        Assert.Equal(ActivityStatusCode.Ok, root.Status);
        Assert.Equal("RETRIEVER", cap.One("mindora.retrieve").GetTagItem("openinference.span.kind"));
        Assert.Equal("chunk:1", cap.One("mindora.retrieve").GetTagItem("retrieval.documents.0.document.id"));
        var llm = cap.One("mindora.llm.generate");
        Assert.Equal("LLM", llm.GetTagItem("openinference.span.kind"));
        Assert.Equal("fake-chat", llm.GetTagItem("llm.model_name"));
        var gate = Assert.Single(cap.Spans, a => a.DisplayName == "mindora.claim_gate");
        Assert.Equal("GUARDRAIL", gate.GetTagItem("openinference.span.kind"));
        Assert.Equal(true, gate.GetTagItem("mindora.gate.accepted"));
        Assert.Equal("GUARDRAIL", cap.One("mindora.response").GetTagItem("openinference.span.kind"));
    }

    [Fact]
    public async Task A_rejected_draft_is_visible_as_a_failed_claim_gate()
    {
        using var cap = new Capture();
        var answer = await Engine((_, _) => WrongDraft, Policy, Kickoff).AskAsync(Question, default);
        Assert.Equal("source-statements", answer.Generator);
        var gates = cap.Spans.Where(a => a.DisplayName == "mindora.claim_gate").ToList();
        Assert.Contains(gates, g => Equals(g.GetTagItem("mindora.gate.accepted"), false) && Equals(g.GetTagItem("mindora.gate.stage"), "claim-contradicted"));
        Assert.Contains(gates, g => Equals(g.GetTagItem("mindora.gate.accepted"), true));
        Assert.Equal("claim-contradicted", cap.One("mindora.query").GetTagItem("mindora.answer.overridden_stage"));
    }

    [Fact]
    public async Task Content_is_not_exported_unless_capture_is_on()
    {
        using var cap = new Capture();
        await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);
        var allTags = cap.Spans.SelectMany(s => s.TagObjects).ToList();
        Assert.DoesNotContain(allTags, t => t.Key is "input.value" or "output.value" || t.Key.EndsWith(".document.content"));
        Assert.DoesNotContain(allTags, t => t.Value is string v && (v.Contains("personal devices") || v.Contains("security officer")));
    }

    [Fact]
    public async Task Captured_content_is_redacted_and_truncated()
    {
        using var cap = new Capture();
        MindoraTelemetry.CaptureContent = true;
        var secret = "Bearer abcdefghijklmnopqrstuvwxyz0123456789";
        await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question + " My key is sk-abcdefghijklmnopqrstuvwxyz123456, mail me at owner@example.com " + secret, default);
        var input = (string)cap.One("mindora.query").GetTagItem("input.value")!;
        Assert.Contains("Can contractors access", input);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz123456", input);
        Assert.DoesNotContain("owner@example.com", input);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz0123456789", input);
        Assert.Contains(TelemetryRedaction.Marker, input);
        Assert.Contains("never from personal devices", (string)cap.One("mindora.query").GetTagItem("output.value")!);
        Assert.All(cap.Spans.SelectMany(s => s.TagObjects).Where(t => t.Value is string), t => Assert.True(((string)t.Value!).Length <= MindoraTelemetry.MaxContentChars + 20, t.Key));
    }

    [Theory]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature")]
    [InlineData("api_key=0123456789abcdef0123")]
    [InlineData("password: hunter2hunter2")]
    [InlineData("token ghp_0123456789abcdefghijABCDEFGHIJ012345")]
    [InlineData("contact someone@example.org please")]
    public void Redaction_removes_secrets_and_addresses(string text)
    {
        var r = TelemetryRedaction.Redact(text);
        Assert.Contains(TelemetryRedaction.Marker, r);
        Assert.DoesNotContain("hunter2hunter2", r);
        Assert.DoesNotContain("someone@example.org", r);
        Assert.DoesNotContain("0123456789abcdef0123", r);
    }

    [Fact]
    public async Task An_error_is_recorded_on_the_span_with_a_redacted_message()
    {
        using var cap = new Capture();
        var engine = new QueryEngine(new ScriptedRetriever(_ => throw new InvalidOperationException("index failed for key sk-abcdefghijklmnopqrstuvwxyz123456")),
            new FakeChat((_, _) => GoodDraft), new RetrievalOptions(), new AgenticOptions());
        await Assert.ThrowsAnyAsync<Exception>(() => engine.AskAsync(Question, default));
        var errored = cap.Spans.Where(s => s.Status == ActivityStatusCode.Error).ToList();
        Assert.Contains(errored, s => s.DisplayName == "mindora.query");
        var ev = Assert.Single(cap.One("mindora.query").Events, e => e.Name == "exception");
        var message = ev.Tags.First(t => t.Key == "exception.message").Value as string;
        Assert.Contains("index failed", message);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz123456", message);
    }

    [Fact]
    public async Task Tracing_does_not_change_the_answer()
    {
        var off = await Engine((_, _) => WrongDraft, Policy, Kickoff).AskAsync(Question, default);
        Answer on;
        using (new Capture()) on = await Engine((_, _) => WrongDraft, Policy, Kickoff).AskAsync(Question, default);
        Assert.Equal(off.Text, on.Text);
        Assert.Equal(off.Generator, on.Generator);
        Assert.Equal(off.GroundingValidated, on.GroundingValidated);
        Assert.Equal(off.Citations.Select(c => c.ChunkId), on.Citations.Select(c => c.ChunkId));
    }

    [Fact]
    public async Task The_exporter_sends_otlp_protobuf_to_the_local_endpoint_without_content()
    {
        var bodies = new ConcurrentQueue<(string Path, string? Type, byte[] Body)>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var collector = builder.Build();
        collector.MapPost("/v1/traces", async (HttpContext ctx) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            bodies.Enqueue((ctx.Request.Path, ctx.Request.ContentType, ms.ToArray()));
            return Results.Ok();
        });
        await collector.StartAsync();
        var address = collector.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        var provider = Tracing.Start(new ObservabilityOptions { Enabled = true, OtlpEndpoint = address + "/v1/traces", ProjectName = "mindora-test" });
        Assert.NotNull(provider);
        try { await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default); }
        finally { Tracing.Stop(provider); }
        await collector.StopAsync();

        Assert.NotEmpty(bodies);
        var all = bodies.SelectMany(b => b.Body).ToArray();
        var text = Encoding.UTF8.GetString(all);
        Assert.All(bodies, b => { Assert.Equal("/v1/traces", b.Path); Assert.Equal("application/x-protobuf", b.Type); });
        Assert.Contains("mindora.query", text);
        Assert.Contains("mindora.claim_gate", text);
        Assert.Contains("openinference.project.name", text);
        Assert.Contains("mindora-test", text);
        Assert.DoesNotContain("personal devices", text); // content capture is off by default
    }

    [Fact]
    public async Task An_unreachable_collector_does_not_delay_queries_and_shutdown_is_bounded()
    {
        var provider = Tracing.Start(new ObservabilityOptions { Enabled = true, OtlpEndpoint = "http://127.0.0.1:9/v1/traces", ExportTimeoutMs = 500 });
        Assert.NotNull(provider);
        var sw = Stopwatch.StartNew();
        Answer answer;
        try
        {
            answer = await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);
            for (var i = 0; i < 5; i++) await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default);
        }
        finally
        {
            var queries = sw.ElapsedMilliseconds;
            Assert.True(queries < 5000, $"queries took {queries} ms");
            sw.Restart();
            Tracing.Stop(provider, 2000);
        }
        Assert.True(sw.ElapsedMilliseconds < 8000, $"shutdown took {sw.ElapsedMilliseconds} ms");
        Assert.True(answer.GroundingValidated);
        Assert.False(MindoraTelemetry.Active);
    }

    [Fact]
    public async Task Tracing_writes_nothing_to_the_data_folder()
    {
        var data = Directory.CreateTempSubdirectory("mindora-obs-").FullName;
        try
        {
            var o = new MindoraOptions { DataPath = data };
            o.Observability.Enabled = true;
            o.Observability.OtlpEndpoint = "http://127.0.0.1:9/v1/traces";
            o.Observability.ExportTimeoutMs = 300;
            var provider = Tracing.Start(o.Observability);
            try { await Engine((_, _) => GoodDraft, Policy, Kickoff).AskAsync(Question, default); }
            finally { Tracing.Stop(provider, 1000); }
            Assert.Empty(Directory.EnumerateFileSystemEntries(data));
        }
        finally { Directory.Delete(data, true); }
    }
}

[CollectionDefinition(ObservabilityTests.Name, DisableParallelization = true)]
public class ObservabilityCollection;
