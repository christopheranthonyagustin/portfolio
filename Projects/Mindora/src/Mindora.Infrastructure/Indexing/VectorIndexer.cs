using Microsoft.Extensions.Logging;
using Mindora.Core;
using Mindora.Core.Dedup;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Indexing;

public sealed record IndexSummary(bool Available, int Embedded, int FromCache, int Upserted, int Removed, int SemanticProposals, string? Reason)
{
    public override string ToString() => Available
        ? $"embedded={Embedded} cache_hits={FromCache} upserted={Upserted} removed_orphans={Removed} semantic_proposals={SemanticProposals}"
        : $"vector indexing skipped (degraded mode): {Reason}";
}

/// <summary>
/// Embed/Index stage. Only chunks that are new or whose text changed are embedded; identical text reuses the
/// cached embedding (keyed by content hash). Runs in degraded mode (lexical only) when Ollama/Qdrant are unavailable.
/// </summary>
public sealed class VectorIndexer(Store store, IEmbeddingProvider embedder, IVectorStore vectors, MindoraOptions options, ILogger<VectorIndexer> log)
{
    public async Task<IndexSummary> IndexPendingAsync(CancellationToken ct, int maxChunks = 100_000)
    {
        if (!await embedder.IsAvailableAsync(ct))
            return new(false, 0, 0, 0, 0, 0, $"embedding model '{embedder.Model}' not available in Ollama");
        if (!await vectors.IsAvailableAsync(ct))
            return new(false, 0, 0, 0, 0, 0, $"vector store '{vectors.Name}' not reachable");

        await CheckEmbeddingCompatibilityAsync(ct);

        int embedded = 0, cached = 0, upserted = 0, proposals = 0;
        var ensured = false;
        var touchedSources = new HashSet<long>();
        while (upserted < maxChunks)
        {
            ct.ThrowIfCancellationRequested();
            var batch = store.ChunksNeedingVectors(embedder.Model, Math.Max(1, options.Ollama.EmbeddingBatchSize) * 4);
            if (batch.Count == 0) break;

            var vectorsFor = new float[batch.Count][];
            var toEmbed = new List<int>();
            for (var i = 0; i < batch.Count; i++)
            {
                var c = store.GetCachedEmbedding(batch[i].ChunkHash, embedder.Model);
                if (c is not null) { vectorsFor[i] = c; cached++; }
                else toEmbed.Add(i);
            }
            if (toEmbed.Count > 0)
            {
                var embeddings = await embedder.EmbedAsync(toEmbed.Select(i => batch[i].Text).ToList(), ct);
                CheckDimension(embeddings);
                for (var j = 0; j < toEmbed.Count; j++)
                {
                    vectorsFor[toEmbed[j]] = embeddings[j];
                    store.PutCachedEmbedding(batch[toEmbed[j]].ChunkHash, embedder.Model, embeddings[j]);
                }
                embedded += toEmbed.Count;
            }
            if (!ensured)
            {
                await vectors.EnsureCollectionAsync(vectorsFor[0].Length, ct);
                ensured = true;
            }
            await vectors.UpsertAsync(batch.Select((c, i) => (c.Id, c.SourceId, vectorsFor[i])).ToList(), ct);
            store.MarkVectorSynced(batch.Select(c => (c.Id, c.ChunkHash)), embedder.Model);
            upserted += batch.Count;
            foreach (var c in batch) touchedSources.Add(c.SourceId);
        }

        // Semantic duplicate candidates (proposal only) for newly indexed sources: compare first chunk vectors.
        foreach (var sid in touchedSources.Take(500))
        {
            var first = store.ChunksForSource(sid).FirstOrDefault();
            if (first is null) continue;
            var v = store.GetCachedEmbedding(first.ChunkHash, embedder.Model);
            if (v is null) continue;
            var hits = await vectors.SearchAsync(v, 5, ct);
            var others = store.GetChunks(hits.Select(h => h.ChunkId)).ToDictionary(c => c.ChunkId);
            foreach (var h in hits)
            {
                if (!others.TryGetValue(h.ChunkId, out var oc) || oc.SourceId == sid || oc.SourceId < sid) continue;
                var d = DedupEngine.SemanticCandidate(oc.SourceId, oc.SourceUri, h.Score, options.Dedup.SemanticThreshold);
                if (d is null) continue;
                var src = store.GetSource(sid);
                if (store.DedupDecisions(sid).Any(x => x.Layer == "semantic" && x.Related == oc.SourceId)) continue;
                store.AddDedupDecision(sid, src?.Identity ?? sid.ToString(), d);
                proposals++;
            }
            store.SetSourceStatus(sid, Core.Model.SourceStatus.Indexed);
        }

        // Sources whose changed text only removed chunks (or kept all of them) are complete without new vectors.
        store.MarkFullyIndexed(embedder.Model);

        // Remove vectors for chunks deleted locally (changed/missing sources), recorded by a trigger.
        var tombstones = store.VectorTombstones();
        var removed = 0;
        if (tombstones.Count > 0)
        {
            await vectors.DeleteAsync(tombstones, ct);
            store.ClearVectorTombstones(tombstones);
            removed = tombstones.Count;
        }
        log.LogInformation("Vector indexing: {Embedded} embedded, {Cached} from cache, {Upserted} upserted", embedded, cached, upserted);
        store.Audit("index.vectors", vectors.Name, new { embedded, cached, upserted, model = embedder.Model });
        return new(true, embedded, cached, upserted, removed, proposals, null);
    }

    public static string FingerprintKey(string model) => "embedding.fingerprint." + model;
    public static string DimensionKey(string model) => "embedding.dimension." + model;

    /// <summary>
    /// Detects an incompatible change of the embedding model behind the same name (new digest, quantization or settings).
    /// The first time, the current fingerprint is recorded. On a change, a controlled re-embedding starts: the change is
    /// audited, cached embeddings and vectors of that model are discarded, and every chunk is embedded again in batches
    /// (old and new vectors are never mixed). When the model cannot be described (Ollama down), nothing happens.
    /// </summary>
    public async Task<bool> CheckEmbeddingCompatibilityAsync(CancellationToken ct)
    {
        var current = await embedder.DescribeAsync(ct);
        if (current is null) return false;
        var key = FingerprintKey(embedder.Model);
        var stored = store.GetSetting(key);
        if (stored is null) { store.SetSetting(key, current); return false; }
        if (stored == current) return false;
        await ReembedAllAsync($"embedding model changed: '{stored}' → '{current}'", ct);
        store.SetSetting(key, current);
        return true;
    }

    /// <summary>Discards this model's cached embeddings and vectors; the indexing loop then re-embeds every chunk.</summary>
    public async Task ReembedAllAsync(string reason, CancellationToken ct)
    {
        log.LogWarning("Controlled re-embedding for {Model}: {Reason}", embedder.Model, reason);
        store.Audit("embedding.reembed", embedder.Model, new { reason, chunks = store.Stats().GetValueOrDefault("chunks") });
        store.DeleteEmbeddings(embedder.Model);
        store.ClearVectorSync();
        store.SetSetting(DimensionKey(embedder.Model), "");
        await vectors.DropAllAsync(ct);
    }

    private void CheckDimension(IReadOnlyList<float[]> embeddings)
    {
        if (embeddings.Count == 0) return;
        var dim = embeddings[0].Length;
        if (embeddings.Any(e => e.Length != dim || e.Any(x => !float.IsFinite(x))))
            throw new InvalidOperationException($"Embedding model '{embedder.Model}' returned vectors of mixed dimension or with non-finite values; nothing was stored.");
        var key = DimensionKey(embedder.Model);
        var stored = store.GetSetting(key);
        if (string.IsNullOrEmpty(stored)) store.SetSetting(key, dim.ToString());
        else if (stored != dim.ToString())
            throw new InvalidOperationException($"Embedding model '{embedder.Model}' now returns {dim} dimensions instead of {stored}. Run 'mindora reindex --vectors' to re-embed everything.");
    }
}
