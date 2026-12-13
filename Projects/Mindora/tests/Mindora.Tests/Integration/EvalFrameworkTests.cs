using System.Security.Cryptography;
using Mindora.App.Evaluation;
using Mindora.Core.Evaluation;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;
using Xunit;

namespace Mindora.Tests.Integration;

/// <summary>
/// The evaluation framework end to end on the fixture benchmark, with the hash-baseline embedder (no Ollama needed):
/// isolated index, untouched corpus and production data, suite equivalence with separate retrieval modes.
/// </summary>
public class EvalFrameworkTests
{
    private static string FixturePath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "benchmarks", "retrieval", "fixture-v1.json");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("benchmarks/retrieval/fixture-v1.json not found above the test output folder.");
    }

    private static Dictionary<string, string> HashTree(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    [Fact]
    public async Task Fixture_benchmark_runs_in_an_isolated_index_without_touching_corpus_or_production()
    {
        using var env = new TestEnv();
        var production = env.Options;
        env.WriteNote("Production note.md", "# Production\n\nThis note belongs to the production vault.");
        await env.Get<IngestionPipeline>().ScanAsync(CancellationToken.None);
        await env.Get<VectorIndexer>().IndexPendingAsync(CancellationToken.None);
        var prodSources = env.Get<Store>().Count("SELECT COUNT(*) FROM sources");
        var prodChunks = env.Get<Store>().Count("SELECT COUNT(*) FROM chunks");
        var prodPoints = env.Vectors.PointIds.OrderBy(x => x).ToList();
        Assert.True(prodSources > 0 && prodPoints.Count > 0);
        var dataset = BenchmarkDataset.Load(FixturePath());
        Assert.Empty(dataset.Validate());
        var corpus = FixtureCorpus.Materialize(dataset, Path.Combine(env.Root, "fixtures"));
        var before = HashTree(corpus);
        var prodVaultBefore = HashTree(env.Vault);

        var cfg = ExperimentConfig.FromProduction(production);
        cfg.Embedding.Model = "hash-baseline";
        BenchmarkResult result;
        string evalData;
        using (var index = await EvalIndex.OpenAsync(production, cfg, corpus, "fixture:" + dataset.ContentHash, forFixture: true, null, CancellationToken.None))
        {
            evalData = index.DataPath;
            Assert.StartsWith(Path.Combine(production.DataPath, "eval", "indexes"), evalData);
            Assert.True(index.Stats.Sources >= dataset.Documents.Count - 1, $"only {index.Stats.Sources} of {dataset.Documents.Count} fixture documents indexed");
            Assert.True(index.Stats.Chunks >= index.Stats.Sources);

            var suites = new HashSet<string>(Suites.All);
            result = await new BenchmarkRunner(index, dataset, suites, generator: null).RunAsync(CancellationToken.None);

            // Suite equivalence: the lists recorded from one traced retrieval equal separate single-mode retrievals.
            var q = dataset.Queries.First(x => x.Type != QueryTypes.Negative).Query;
            var trace = await index.Retriever.TraceAsync(q, RetrievalMode.HybridRerank, CancellationToken.None);
            var lexOnly = await index.Retriever.TraceAsync(q, RetrievalMode.Lexical, CancellationToken.None);
            var denseOnly = await index.Retriever.TraceAsync(q, RetrievalMode.Dense, CancellationToken.None);
            var hybridOnly = await index.Retriever.TraceAsync(q, RetrievalMode.Hybrid, CancellationToken.None);
            Assert.Equal(trace.Lexical.Select(c => c.ChunkId), lexOnly.Ranked.Select(c => c.ChunkId));
            Assert.Equal(trace.Dense.Select(c => c.ChunkId), denseOnly.Ranked.Select(c => c.ChunkId));
            Assert.Equal(trace.Fused.Select(c => c.ChunkId), hybridOnly.Ranked.Select(c => c.ChunkId));
            Assert.Empty(lexOnly.Dense);
            Assert.Empty(denseOnly.Lexical);
        }

        // Every ranking suite ran on every answerable query; negatives went to the no-answer results.
        var answerable = dataset.Queries.Count(x => x.Type != QueryTypes.Negative);
        foreach (var s in Suites.Ranking)
            Assert.Equal(answerable, result.Outcomes.Count(o => o.Suite == s && o.Metrics is not null));
        Assert.Equal(dataset.Queries.Count - answerable, result.Outcomes.Count(o => o.Suite == Suites.NoAnswer));
        Assert.Empty(result.Issues);
        var lexicalRecall = result.Outcomes.Where(o => o.Suite == Suites.Lexical).Average(o => o.Metrics!.Recall10);
        Assert.True(lexicalRecall > 0.5, $"lexical Recall@10 {lexicalRecall:0.000}");
        // Results never hold chunk text.
        Assert.All(result.Outcomes.SelectMany(o => o.Top), h => Assert.DoesNotContain("\n", h.Source));

        // Nothing written into the corpus or the production vault, nothing indexed into the production database.
        Assert.Equal(before, HashTree(corpus));
        Assert.Equal(prodVaultBefore, HashTree(env.Vault));
        Assert.Equal(prodSources, env.Get<Store>().Count("SELECT COUNT(*) FROM sources"));
        Assert.Equal(prodChunks, env.Get<Store>().Count("SELECT COUNT(*) FROM chunks"));
        Assert.Equal(prodPoints, env.Vectors.PointIds.OrderBy(x => x).ToList());
    }

    [Fact]
    public void Eval_services_refuse_the_production_data_folder_and_collection()
    {
        using var env = new TestEnv();
        var cfg = ExperimentConfig.FromProduction(env.Options);
        Assert.Throws<InvalidOperationException>(() => EvalIndex.CreateServices(env.Options, cfg, env.Vault, env.Options.DataPath, "x", false, null));
    }

    [Fact]
    public void Experiment_files_overlay_production_and_are_validated()
    {
        using var env = new TestEnv();
        var dir = Path.Combine(env.Root, "exp");
        Directory.CreateDirectory(dir);
        var ok = Path.Combine(dir, "ok.json");
        File.WriteAllText(ok, """{ "name": "small", "chunking": { "max_chars": 900 }, "retrieval": { "fusion_method": "linear" } }""");
        var cfg = ExperimentConfig.Load(ok, env.Options);
        Assert.Equal("small", cfg.Name);
        Assert.Equal(900, cfg.Chunking.MaxChars);
        Assert.Equal(env.Options.Ingestion.MinChunkChars, cfg.Chunking.MinChars);
        Assert.Equal("linear", cfg.Retrieval.FusionMethod);
        Assert.Equal(env.Options.Retrieval.TopK, cfg.Retrieval.TopK);
        Assert.NotEqual(ExperimentConfig.FromProduction(env.Options).IndexKey("c"), cfg.IndexKey("c"));

        var bad = Path.Combine(dir, "bad.json");
        File.WriteAllText(bad, """{ "retrieval": { "reranker": "cross-encoder" } }""");
        Assert.Throws<ArgumentException>(() => ExperimentConfig.Load(bad, env.Options));

        // Every shipped experiment file is valid.
        var shipped = Path.Combine(Path.GetDirectoryName(FixturePath())!, "experiments");
        foreach (var f in Directory.EnumerateFiles(shipped, "*.json")) ExperimentConfig.Load(f, env.Options);
    }

    [Fact]
    public async Task Changed_embedding_fingerprint_triggers_a_controlled_reembedding()
    {
        using var env = new TestEnv();
        env.WriteNote("a.md", "# A\n\nAlpha note about backups running nightly.");
        env.WriteNote("b.md", "# B\n\nBeta note about the home network and its VLANs.");
        await env.Get<IngestionPipeline>().ScanAsync(CancellationToken.None);
        var indexer = env.Get<VectorIndexer>();
        var store = env.Get<Store>();

        env.Embedder.Fingerprint = "fake@aaaa";
        var first = await indexer.IndexPendingAsync(CancellationToken.None);
        Assert.True(first.Embedded > 0);
        Assert.Equal("fake@aaaa", store.GetSetting(VectorIndexer.FingerprintKey(env.Embedder.Model)));

        var unchanged = await indexer.IndexPendingAsync(CancellationToken.None);
        Assert.Equal(0, unchanged.Embedded);

        env.Embedder.Fingerprint = "fake@bbbb";
        var texts = env.Embedder.TextsEmbedded;
        var second = await indexer.IndexPendingAsync(CancellationToken.None);
        Assert.Equal(first.Embedded, second.Embedded);
        Assert.True(env.Embedder.TextsEmbedded > texts);
        Assert.Equal("fake@bbbb", store.GetSetting(VectorIndexer.FingerprintKey(env.Embedder.Model)));
        Assert.True(store.Count("SELECT COUNT(*) FROM audit WHERE event = 'embedding.reembed'") == 1);
    }
}
