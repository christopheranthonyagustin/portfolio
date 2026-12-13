using Mindora.Core.Options;
using Mindora.Infrastructure.Indexing;

namespace Mindora.Tests.Integration;

/// <summary>
/// Integration tests against the REAL local Ollama (bge-m3) and Qdrant. They are skipped (not passed) when the services
/// are not running. Each test uses its own Qdrant collection and deletes it afterwards.
/// </summary>
public class RealOllamaQdrantTests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    [SkippableFact]
    public async Task Bge_m3_embeddings_are_1024_dimensional_and_semantically_ordered()
    {
        var e = new OllamaEmbeddingProvider(Http, new OllamaOptions());
        Skip.IfNot(await e.IsAvailableAsync(default), "Ollama with bge-m3 is not available.");
        var v = await e.EmbedAsync(["The worker restarts failed jobs from a durable queue.", "Jobs survive a crash because the queue is persisted.", "Bananas are yellow fruit."], default);
        Assert.Equal(1024, v[0].Length);
        var related = Mindora.Core.Text.Fingerprints.Cosine(v[0], v[1]);
        var unrelated = Mindora.Core.Text.Fingerprints.Cosine(v[0], v[2]);
        Assert.True(related > unrelated, $"related {related:F3} vs unrelated {unrelated:F3}");
    }

    [SkippableFact]
    public async Task Qdrant_collection_upsert_search_delete_and_count()
    {
        var o = new QdrantOptions { Collection = "mindora_test_" + Guid.NewGuid().ToString("N")[..8] };
        var q = new QdrantVectorStore(Http, o, "unit");
        Skip.IfNot(await q.IsAvailableAsync(default), "Qdrant is not reachable at " + o.BaseUrl);
        try
        {
            await q.EnsureCollectionAsync(4, default);
            await q.EnsureCollectionAsync(4, default); // idempotent
            await q.UpsertAsync([(1, 10, [1f, 0, 0, 0]), (2, 10, [0, 1f, 0, 0]), (3, 11, [0.9f, 0.1f, 0, 0])], default);
            Assert.Equal(3, await q.CountAsync(default));
            var hits = await q.SearchAsync([1f, 0, 0, 0], 2, default);
            Assert.Equal(1, hits[0].ChunkId);
            Assert.Equal(3, hits[1].ChunkId);
            await q.DeleteAsync([1], default);
            Assert.Equal(2, await q.CountAsync(default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => q.EnsureCollectionAsync(8, default)); // dimension guard
        }
        finally
        {
            await q.DropCollectionAsync(default);
        }
    }

    [SkippableFact]
    public async Task End_to_end_with_real_bge_m3_and_qdrant()
    {
        var probeE = new OllamaEmbeddingProvider(Http, new OllamaOptions());
        var probeQ = new QdrantVectorStore(Http, new QdrantOptions(), "probe");
        Skip.IfNot(await probeE.IsAvailableAsync(default) && await probeQ.IsAvailableAsync(default), "Ollama bge-m3 and Qdrant are both required.");
        var collection = "mindora_e2e_" + Guid.NewGuid().ToString("N")[..8];
        using var env = new TestEnv(c => c["Mindora:Qdrant:Collection"] = collection, realOllamaAndQdrant: true);
        try
        {
            env.WriteNote("Projects/Home/Heating.md", "# Heating\nThe thermostat schedule lowers the temperature to 17 degrees at night and raises it at 6 am.");
            env.WriteNote("Projects/Home/Garden.md", "# Garden\nTomatoes are watered by a drip irrigation timer every morning in summer.");
            await env.Get<Mindora.Infrastructure.Ingestion.IngestionPipeline>().ScanAsync(default);
            var idx = await env.Get<VectorIndexer>().IndexPendingAsync(default);
            Assert.True(idx.Available, idx.Reason);
            Assert.True(idx.Embedded > 0);
            // Semantic query with no lexical overlap with "thermostat"/"temperature".
            var a = await env.Get<Mindora.Core.Retrieval.QueryEngine>().AskAsync("When does the house get colder in the evening?", default, Mindora.Core.Retrieval.RetrievalStrategy.Hybrid);
            Assert.NotEmpty(a.Evidence);
            Assert.Equal("Heating", a.Evidence[0].Title);
            Assert.Contains("dense", a.Evidence[0].Retriever);
        }
        finally
        {
            await env.Get<QdrantVectorStore>().DropCollectionAsync(default);
        }
    }
}
