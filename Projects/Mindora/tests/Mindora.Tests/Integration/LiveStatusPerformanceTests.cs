using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Mindora.App;
using Mindora.Core;
using Mindora.Infrastructure.Data;

namespace Mindora.Tests.Integration;

/// <summary>Final remediation 2026-12-14 (P4): the live reading probes services in parallel, bounded, and is never cached.</summary>
public class LiveStatusPerformanceTests
{
    private sealed class HangingEmbedder : IEmbeddingProvider
    {
        public string Model => "hanging-embedder";
        public async Task<bool> IsAvailableAsync(CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return true; }
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class SwitchEmbedder : IEmbeddingProvider
    {
        public bool Up { get; set; } = true;
        public string Model => "switch-embedder";
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Up);
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => throw new NotSupportedException();
    }

    private static HealthService Health(TestEnv env, IEmbeddingProvider embedder) =>
        new(env.Options, env.Services.GetRequiredService<Store>(), embedder, env.Services.GetRequiredService<IChatModel>(),
            env.Services.GetRequiredService<IVectorStore>(), env.Services.GetRequiredService<IImageToText>(), env.Services.GetRequiredService<ITranscriber>());

    [Fact]
    public async Task A_probe_that_does_not_answer_is_reported_as_such_within_the_bound()
    {
        using var env = new TestEnv();
        var sw = Stopwatch.StartNew();
        var live = await Health(env, new HangingEmbedder()).LiveEvidenceAsync(default);
        sw.Stop();
        Assert.NotNull(live);
        Assert.Contains("no answer within 3 s", live!.Text);
        Assert.True(sw.Elapsed < HealthService.LiveProbeTimeout + TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
        Assert.Contains("SQLite database: reachable", live.Text);
    }

    [Fact]
    public async Task Every_reading_reflects_the_current_state_not_a_cached_one()
    {
        using var env = new TestEnv();
        var embedder = new SwitchEmbedder();
        var health = Health(env, embedder);
        Assert.Contains("state: ok (ollama switch-embedder)", (await health.LiveEvidenceAsync(default))!.Text);
        embedder.Up = false;
        Assert.Contains("state: unavailable", (await health.LiveEvidenceAsync(default))!.Text);
    }
}
