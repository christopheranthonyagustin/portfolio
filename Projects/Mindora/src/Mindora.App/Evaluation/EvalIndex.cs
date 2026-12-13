using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mindora.Core;
using Mindora.Core.Evaluation;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Evaluation;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.App.Evaluation;

/// <summary>
/// One experiment: the index-shaping settings (chunking, embedding model, vector backend and similarity) and the
/// retrieval/context settings. Only the index-shaping part decides whether an evaluation index can be reused.
/// </summary>
public sealed class ExperimentConfig
{
    public string Name { get; set; } = "production";
    public string? Description { get; set; }
    public ChunkingSettings Chunking { get; set; } = new();
    public EmbeddingSettings Embedding { get; set; } = new();
    public VectorSettings Vectors { get; set; } = new();
    public RetrievalOptions Retrieval { get; set; } = new();

    public sealed class ChunkingSettings
    {
        public string Strategy { get; set; } = ChunkingStrategies.Structure;
        public int MaxChars { get; set; } = 1800;
        public int MinChars { get; set; } = 200;
        public int OverlapChars { get; set; } = 0;
        public ChunkingConfig ToConfig() => new(Strategy, MaxChars, MinChars, OverlapChars);
    }

    public sealed class EmbeddingSettings
    {
        /// <summary>Ollama model name, or "hash-baseline" (lexical hashing, no model; for comparison only).</summary>
        public string Model { get; set; } = "bge-m3";
    }

    public sealed class VectorSettings
    {
        /// <summary>"memory" (exact search, isolated, default) or "qdrant" (a separate mindora_eval_* collection, HNSW like production).</summary>
        public string Backend { get; set; } = "memory";
        /// <summary>"cosine" or "dot".</summary>
        public string Similarity { get; set; } = "cosine";
    }

    /// <summary>The production configuration as currently set in config.json.</summary>
    public static ExperimentConfig FromProduction(MindoraOptions o) => new()
    {
        Name = "production",
        Description = "Settings currently used by the worker (config.json).",
        Chunking = new() { Strategy = o.Ingestion.ChunkingStrategy, MaxChars = o.Ingestion.MaxChunkChars, MinChars = o.Ingestion.MinChunkChars, OverlapChars = o.Ingestion.ChunkOverlapChars },
        Embedding = new() { Model = o.Ollama.EmbeddingModel },
        Retrieval = JsonSerializer.Deserialize<RetrievalOptions>(JsonSerializer.Serialize(o.Retrieval))!
    };

    public static ExperimentConfig Load(string path, MindoraOptions production)
    {
        // Start from production and overlay the file, so an experiment names only what it changes.
        var baseJson = JsonSerializer.SerializeToNode(FromProduction(production), BenchmarkDataset.Json)!.AsObject();
        var overlay = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        Merge(baseJson, overlay);
        var cfg = baseJson.Deserialize<ExperimentConfig>(BenchmarkDataset.Json)!;
        cfg.Validate();
        return cfg;
    }

    private static void Merge(System.Text.Json.Nodes.JsonObject target, System.Text.Json.Nodes.JsonObject overlay)
    {
        foreach (var (k, v) in overlay)
        {
            if (v is System.Text.Json.Nodes.JsonObject o && target[k] is System.Text.Json.Nodes.JsonObject t) Merge(t, o);
            else target[k] = v?.DeepClone();
        }
    }

    public void Validate()
    {
        ChunkingStrategies.Create(Chunking.ToConfig());
        if (Vectors.Backend is not ("memory" or "qdrant")) throw new ArgumentException("vectors.backend must be 'memory' or 'qdrant'.");
        if (Vectors.Similarity is not ("cosine" or "dot")) throw new ArgumentException("vectors.similarity must be 'cosine' or 'dot'.");
        if (Vectors.Backend == "qdrant" && Vectors.Similarity != "cosine") throw new ArgumentException("The qdrant evaluation backend supports cosine only (as production).");
        Store.ParseColumnWeights(Retrieval.LexicalColumnWeights);
        if (Retrieval.FusionMethod is not ("rrf" or "linear")) throw new ArgumentException("retrieval.fusion_method must be 'rrf' or 'linear'.");
        if (Retrieval.Reranker is not ("heuristic-v1" or "none")) throw new ArgumentException("retrieval.reranker must be 'heuristic-v1' or 'none'.");
    }

    /// <summary>Identity of the index this experiment needs (corpus + chunking + embedding model).</summary>
    public string IndexKey(string corpusKey) => Fingerprints.Sha256($"{corpusKey}|{Chunking.ToConfig()}|chunker-v{ChunkingStrategies.AlgorithmVersion}|{Embedding.Model}")[..12];

    public string ToJson() => JsonSerializer.Serialize(this, BenchmarkDataset.Json);
}

/// <summary>
/// An isolated evaluation index: its own SQLite database (under &lt;DataPath&gt;/eval/indexes), its own vector store
/// (in memory, or a separate mindora_eval_* Qdrant collection) and publishing switched off. The production database
/// is only ever opened read-only (to reuse cached embeddings) and the production Qdrant collection is never touched.
/// </summary>
public sealed class EvalIndex : IDisposable
{
    public required ServiceProvider Services { get; init; }
    public required ExperimentConfig Config { get; init; }
    public required string DataPath { get; init; }
    public required string VaultPath { get; init; }
    public required string IndexKey { get; init; }
    public required IEmbeddingProvider Embedder { get; init; }
    public required IVectorStore Vectors { get; init; }
    public string? EmbeddingFingerprint { get; init; }
    public BuildStats Stats { get; init; } = new();

    public Store Store => Services.GetRequiredService<Store>();
    public HybridRetriever Retriever => Services.GetRequiredService<HybridRetriever>();
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public sealed class BuildStats
    {
        public string Scan { get; set; } = "";
        public int Sources { get; set; }
        public int Chunks { get; set; }
        public int EmbeddingsSeeded { get; set; }
        public int Embedded { get; set; }
        public double BuildSeconds { get; set; }
        public double EmbedSeconds { get; set; }
    }

    public static async Task<EvalIndex> OpenAsync(MindoraOptions production, ExperimentConfig cfg, string vaultPath, string corpusKey, bool forFixture,
        ILoggerFactory? logs, CancellationToken ct, Action<string>? progress = null)
    {
        var evalRoot = Path.Combine(production.DataPath, "eval");
        var key = cfg.IndexKey(corpusKey);
        var data = Path.Combine(evalRoot, "indexes", key);
        var (sp, embedder, vectors) = CreateServices(production, cfg, vaultPath, data, key, forFixture, logs);
        var stats = new BuildStats();
        var sw = Stopwatch.StartNew();
        var pipeline = sp.GetRequiredService<IngestionPipeline>();
        progress?.Invoke($"indexing {(forFixture ? "fixture corpus" : "vault")} into isolated index {key} ({cfg.Chunking.ToConfig()})");
        var summaries = new List<string>();
        for (var pass = 0; pass < 20; pass++)
        {
            var scan = await pipeline.ScanAsync(ct);
            summaries.Add(scan.ToString());
            if (scan.Deferred == 0) break;
        }
        stats.Scan = summaries[^1];
        var store = sp.GetRequiredService<Store>();
        store.ResolveLinks();

        if (!await embedder.IsAvailableAsync(ct))
            throw new InvalidOperationException($"Embedding model '{embedder.Model}' is not available (is Ollama running with the model pulled?). Use --embedder hash-baseline to run without it.");

        // Reuse embeddings: shared evaluation cache, then the production cache (read-only). Identical text and model → identical vector.
        stats.EmbeddingsSeeded = SeedEmbeddings(store, embedder.Model, Path.Combine(evalRoot, "embedding-cache.db"), production.DatabasePath, progress);

        // Vectors are rebuilt from the cache every run, so nothing stale survives between runs.
        store.ClearVectorSync();
        await vectors.DropAllAsync(ct);
        var esw = Stopwatch.StartNew();
        var indexer = sp.GetRequiredService<VectorIndexer>();
        var idx = await indexer.IndexPendingAsync(ct);
        if (!idx.Available) throw new InvalidOperationException("Vector indexing failed: " + idx.Reason);
        stats.Embedded = idx.Embedded;
        stats.EmbedSeconds = esw.Elapsed.TotalSeconds;
        SaveToSharedCache(store, embedder.Model, Path.Combine(evalRoot, "embedding-cache.db"));

        var s = store.Stats();
        stats.Sources = (int)store.Count("SELECT COUNT(*) FROM sources WHERE status IN ('Chunked','Indexed','Published') AND linked_to_source_id IS NULL");
        stats.Chunks = (int)s.GetValueOrDefault("chunks");
        stats.BuildSeconds = sw.Elapsed.TotalSeconds;
        progress?.Invoke($"index ready: {stats.Sources} sources, {stats.Chunks} chunks, {stats.EmbeddingsSeeded} embeddings reused, {stats.Embedded} embedded ({stats.BuildSeconds:F0}s)");

        return new EvalIndex
        {
            Services = sp, Config = cfg, DataPath = data, VaultPath = vaultPath, IndexKey = key, Embedder = embedder, Vectors = vectors,
            EmbeddingFingerprint = await embedder.DescribeAsync(ct) ?? embedder.Model, Stats = stats
        };
    }

    /// <summary>
    /// A complete Mindora composition for an isolated evaluation data folder: publishing off (the vault is only read),
    /// no watcher, no receiver, an evaluation-only vector store, the experiment's chunking and retrieval settings.
    /// </summary>
    public static (ServiceProvider Services, IEmbeddingProvider Embedder, IVectorStore Vectors) CreateServices(MindoraOptions production, ExperimentConfig cfg,
        string vaultPath, string data, string key, bool forFixture, ILoggerFactory? logs)
    {
        Directory.CreateDirectory(data);
        var full = Path.GetFullPath(data);
        if (string.Equals(Path.GetFullPath(production.DataPath).TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An evaluation index must not use the production data folder.");
        var collection = $"mindora_eval_{key}";
        var dict = new Dictionary<string, string?>
        {
            ["Mindora:VaultPath"] = vaultPath,
            ["Mindora:DataPath"] = data,
            ["Mindora:Publishing:Enabled"] = "false",
            ["Mindora:Publishing:KnowledgeFolder"] = production.Publishing.KnowledgeFolder,
            ["Mindora:Publishing:ProposalsFolder"] = production.Publishing.ProposalsFolder,
            ["Mindora:Sync:WatchEnabled"] = "false",
            ["Mindora:Sync:MaxFilesPerPass"] = "1000000",
            ["Mindora:Receiver:Enabled"] = "false",
            ["Mindora:Ingestion:ChunkingStrategy"] = cfg.Chunking.Strategy,
            ["Mindora:Ingestion:MaxChunkChars"] = cfg.Chunking.MaxChars.ToString(),
            ["Mindora:Ingestion:MinChunkChars"] = cfg.Chunking.MinChars.ToString(),
            ["Mindora:Ingestion:ChunkOverlapChars"] = cfg.Chunking.OverlapChars.ToString(),
            ["Mindora:Ingestion:ConversationSettleSeconds"] = "0",
            ["Mindora:Ollama:BaseUrl"] = production.Ollama.BaseUrl,
            ["Mindora:Ollama:EmbeddingModel"] = cfg.Embedding.Model,
            ["Mindora:Ollama:EmbeddingBatchSize"] = production.Ollama.EmbeddingBatchSize.ToString(),
            ["Mindora:Ollama:TimeoutSeconds"] = production.Ollama.TimeoutSeconds.ToString(),
            ["Mindora:Ollama:ChatModel"] = production.Ollama.ChatModel,
            ["Mindora:Qdrant:BaseUrl"] = production.Qdrant.BaseUrl,
            ["Mindora:Qdrant:Collection"] = collection,
            ["Mindora:Media:FfmpegPath"] = production.Media.FfmpegPath,
            ["Mindora:Media:WhisperPath"] = production.Media.WhisperPath,
            ["Mindora:Media:WhisperModelPath"] = production.Media.WhisperModelPath,
            ["Mindora:Storage:MinFreeDiskMb"] = production.Storage.MinFreeDiskMb.ToString()
        };
        foreach (var (k, v) in Flatten("Mindora:Retrieval", JsonSerializer.SerializeToElement(cfg.Retrieval))) dict[k] = v;

        var config = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var services = new ServiceCollection();
        if (logs is not null) services.AddSingleton(logs);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddMindora(config);
        // Lists bound from configuration append to their defaults: set them explicitly. The real vault is read with
        // the production exclusions and document types; a fixture vault uses the defaults.
        services.PostConfigure<MindoraOptions>(o =>
        {
            if (!forFixture)
            {
                o.Vault.ExcludedRelativePaths = [.. production.Vault.ExcludedRelativePaths];
                o.Vault.DocumentExtensions = [.. production.Vault.DocumentExtensions];
                o.Ingestion.DocumentRoots = [.. production.Ingestion.DocumentRoots];
            }
            o.Publishing.Enabled = false;
            o.Sync.WatchEnabled = false;
        });

        IEmbeddingProvider? embedder = cfg.Embedding.Model == "hash-baseline" ? new HashEmbedder() : null;
        if (embedder is not null) services.AddSingleton(embedder);
        IVectorStore? vectors = cfg.Vectors.Backend == "qdrant" ? null : new ExactVectorStore(cfg.Vectors.Similarity);
        if (vectors is not null) services.AddSingleton(vectors);
        var sp = services.BuildServiceProvider();
        embedder ??= sp.GetRequiredService<IEmbeddingProvider>();
        vectors ??= sp.GetRequiredService<IVectorStore>();
        if (vectors is QdrantVectorStore q && !q.Collection.StartsWith("mindora_eval_", StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to use Qdrant collection '{q.Collection}' for evaluation (only mindora_eval_* collections).");
        var o = sp.GetRequiredService<MindoraOptions>();
        if (o.Publishing.Enabled) throw new InvalidOperationException("Publishing must be off in an evaluation index.");
        return (sp, embedder, vectors);
    }
    private static IEnumerable<KeyValuePair<string, string?>> Flatten(string prefix, JsonElement e)
    {
        foreach (var p in e.EnumerateObject())
            yield return new($"{prefix}:{p.Name}", p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => p.Value.GetRawText()
            });
    }

    /// <summary>Copies cached embeddings for this index's chunk texts from the shared evaluation cache and the production database (read-only).</summary>
    private static int SeedEmbeddings(Store store, string model, string sharedCache, string productionDb, Action<string>? progress)
    {
        List<string> needed;
        using (var c = store.Db.Open())
            needed = Db.Query(c, "SELECT DISTINCT c.chunk_hash FROM chunks c LEFT JOIN embeddings e ON e.chunk_hash=c.chunk_hash AND e.model=$m WHERE e.chunk_hash IS NULL",
                r => r.GetString(0), ("$m", model));
        var seeded = 0;
        foreach (var source in new[] { sharedCache, productionDb })
        {
            if (needed.Count == 0 || !File.Exists(source)) continue;
            try
            {
                using var src = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly }.ToString());
                src.Open();
                var found = new List<(string Hash, byte[] Vector)>();
                foreach (var batch in needed.Chunk(400))
                {
                    using var cmd = src.CreateCommand();
                    var names = batch.Select((h, i) => { cmd.Parameters.AddWithValue("$h" + i, h); return "$h" + i; });
                    cmd.CommandText = $"SELECT chunk_hash, vector FROM embeddings WHERE model=$m AND chunk_hash IN ({string.Join(",", names)})";
                    cmd.Parameters.AddWithValue("$m", model);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) found.Add((r.GetString(0), (byte[])r[1]));
                }
                foreach (var (hash, blob) in found)
                {
                    var v = new float[blob.Length / 4];
                    Buffer.BlockCopy(blob, 0, v, 0, blob.Length);
                    store.PutCachedEmbedding(hash, model, v);
                }
                seeded += found.Count;
                var got = found.Select(f => f.Hash).ToHashSet();
                needed = needed.Where(h => !got.Contains(h)).ToList();
            }
            catch (SqliteException e) { progress?.Invoke($"embedding cache {Path.GetFileName(source)} not usable: {e.Message}"); }
        }
        return seeded;
    }

    private static void SaveToSharedCache(Store store, string model, string sharedCache)
    {
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sharedCache }.ToString());
        dst.Open();
        Db.Exec(dst, "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS embeddings(chunk_hash TEXT NOT NULL, model TEXT NOT NULL, dim INTEGER NOT NULL, vector BLOB NOT NULL, created_at TEXT NOT NULL, PRIMARY KEY(chunk_hash, model));");
        using var c = store.Db.Open();
        var rows = Db.Query(c, "SELECT chunk_hash, dim, vector FROM embeddings WHERE model=$m", r => (r.GetString(0), r.GetInt32(1), (byte[])r[2]), ("$m", model));
        using var tx = dst.BeginTransaction();
        foreach (var (h, dim, v) in rows)
            Db.Exec(dst, "INSERT OR IGNORE INTO embeddings(chunk_hash,model,dim,vector,created_at) VALUES($h,$m,$d,$v,$t)", ("$h", h), ("$m", model), ("$d", dim), ("$v", v), ("$t", Db.Now()));
        tx.Commit();
    }

    public void Dispose()
    {
        if (Vectors is QdrantVectorStore q) q.DropCollectionAsync(CancellationToken.None).GetAwaiter().GetResult();
        Services.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
