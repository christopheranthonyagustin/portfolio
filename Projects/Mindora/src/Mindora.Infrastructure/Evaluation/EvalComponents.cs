using Mindora.Core;
using Mindora.Core.Text;

namespace Mindora.Infrastructure.Evaluation;

/// <summary>
/// Exact (brute-force) vector store for isolated evaluation indexes: nothing is persisted and nothing is shared with
/// the production Qdrant collection. Supports cosine and dot-product similarity for experiments.
/// </summary>
public sealed class ExactVectorStore(string similarity = "cosine") : IVectorStore
{
    private readonly Dictionary<long, (long SourceId, float[] V)> _points = new();
    public string Name => $"exact-{similarity} (evaluation, in memory)";
    public string Similarity => similarity;
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);
    public Task EnsureCollectionAsync(int dimension, CancellationToken ct) => Task.CompletedTask;

    public Task UpsertAsync(IReadOnlyList<(long ChunkId, long SourceId, float[] Vector)> points, CancellationToken ct)
    {
        lock (_points) foreach (var p in points) _points[p.ChunkId] = (p.SourceId, p.Vector);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(IReadOnlyCollection<long> chunkIds, CancellationToken ct)
    {
        lock (_points) foreach (var id in chunkIds) _points.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VectorHit>> SearchAsync(float[] vector, int limit, CancellationToken ct)
    {
        lock (_points)
            return Task.FromResult<IReadOnlyList<VectorHit>>(_points
                .Select(p => new VectorHit(p.Key, similarity == "dot" ? Dot(vector, p.Value.V) : Fingerprints.Cosine(vector, p.Value.V)))
                .OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).Take(limit).ToList());
    }

    public Task<long> CountAsync(CancellationToken ct) { lock (_points) return Task.FromResult((long)_points.Count); }
    public Task DropAllAsync(CancellationToken ct) { lock (_points) _points.Clear(); return Task.CompletedTask; }

    private static double Dot(float[] a, float[] b)
    {
        double s = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) s += a[i] * b[i];
        return s;
    }
}

/// <summary>
/// Hashed bag-of-words "embedding" (deterministic, no model). A lexical BASELINE for comparing real embedding models
/// and for running the framework without Ollama; it is not a semantic model and its results say nothing about BGE-M3.
/// </summary>
public sealed class HashEmbedder(int dim = 256) : IEmbeddingProvider
{
    public string Model => "hash-baseline";
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Embed).ToList());

    public float[] Embed(string text)
    {
        var v = new float[dim];
        var toks = Fingerprints.Tokens(text);
        for (var i = 0; i < toks.Count; i++)
        {
            v[(int)(Fingerprints.Hash64(toks[i]) % (ulong)dim)] += 1f;
            if (i > 0) v[(int)(Fingerprints.Hash64(toks[i - 1] + " " + toks[i]) % (ulong)dim)] += 0.5f;
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < dim; i++) v[i] /= norm;
        return v;
    }
}
