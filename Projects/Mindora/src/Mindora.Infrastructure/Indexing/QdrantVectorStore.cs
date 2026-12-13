using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mindora.Core;
using Mindora.Core.Options;

namespace Mindora.Infrastructure.Indexing;

/// <summary>Qdrant (local) over its REST API. Collection name includes the embedding model so model changes never mix vectors.</summary>
public sealed partial class QdrantVectorStore(HttpClient http, QdrantOptions options, string embeddingModel) : IVectorStore
{
    public string Name => "qdrant";
    public string Collection { get; } = options.Collection + "_" + NonAlnum().Replace(embeddingModel.ToLowerInvariant(), "_");
    private string Base => options.BaseUrl.TrimEnd('/');

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var r = await http.GetAsync(Base + "/readyz", cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task EnsureCollectionAsync(int dimension, CancellationToken ct)
    {
        using var get = await http.GetAsync($"{Base}/collections/{Collection}", ct);
        if (get.StatusCode == HttpStatusCode.OK)
        {
            var info = await get.Content.ReadFromJsonAsync<JsonObject>(ct);
            var size = info?["result"]?["config"]?["params"]?["vectors"]?["size"]?.GetValue<int>();
            if (size is not null && size != dimension)
                throw new InvalidOperationException($"Qdrant collection {Collection} has dimension {size}, expected {dimension}. Run 'mindora reindex --vectors'.");
            return;
        }
        using var put = await http.PutAsJsonAsync($"{Base}/collections/{Collection}", new { vectors = new { size = dimension, distance = "Cosine" } }, ct);
        await Ensure(put, "create collection");
        using var idx = await http.PutAsJsonAsync($"{Base}/collections/{Collection}/index", new { field_name = "source_id", field_schema = "integer" }, ct);
    }

    public async Task UpsertAsync(IReadOnlyList<(long ChunkId, long SourceId, float[] Vector)> points, CancellationToken ct)
    {
        foreach (var batch in points.Chunk(128))
        {
            var body = new { points = batch.Select(p => new { id = p.ChunkId, vector = p.Vector, payload = new { source_id = p.SourceId } }) };
            using var r = await http.PutAsJsonAsync($"{Base}/collections/{Collection}/points?wait=true", body, ct);
            await Ensure(r, "upsert points");
        }
    }

    public async Task DeleteAsync(IReadOnlyCollection<long> chunkIds, CancellationToken ct)
    {
        if (chunkIds.Count == 0) return;
        foreach (var batch in chunkIds.Chunk(512))
        {
            using var r = await http.PostAsJsonAsync($"{Base}/collections/{Collection}/points/delete?wait=true", new { points = batch }, ct);
            if (r.StatusCode == HttpStatusCode.NotFound) return;
            await Ensure(r, "delete points");
        }
    }

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(float[] vector, int limit, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync($"{Base}/collections/{Collection}/points/query", new { query = vector, limit, with_payload = false }, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return [];
        await Ensure(r, "query");
        var json = await r.Content.ReadFromJsonAsync<JsonObject>(ct);
        var pts = json?["result"]?["points"]?.AsArray() ?? [];
        return pts.Select(p => new VectorHit(p!["id"]!.GetValue<long>(), p["score"]!.GetValue<double>())).ToList();
    }

    public async Task<long> CountAsync(CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync($"{Base}/collections/{Collection}/points/count", new { exact = true }, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return 0;
        await Ensure(r, "count");
        var json = await r.Content.ReadFromJsonAsync<JsonObject>(ct);
        return json?["result"]?["count"]?.GetValue<long>() ?? 0;
    }

    public async Task DropCollectionAsync(CancellationToken ct)
    {
        using var r = await http.DeleteAsync($"{Base}/collections/{Collection}", ct);
    }

    public Task DropAllAsync(CancellationToken ct) => DropCollectionAsync(ct);

    /// <summary>Reads stored points (vector and payload) by chunk id, for integrity checks.</summary>
    public async Task<IReadOnlyList<(long ChunkId, long? SourceId, float[] Vector)>> GetPointsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync($"{Base}/collections/{Collection}/points", new { ids, with_vector = true, with_payload = true }, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return [];
        await Ensure(r, "retrieve points");
        var json = await r.Content.ReadFromJsonAsync<JsonObject>(ct);
        return (json?["result"]?.AsArray() ?? []).Select(p => (
            p!["id"]!.GetValue<long>(),
            p["payload"]?["source_id"]?.GetValue<long>(),
            p["vector"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray())).ToList();
    }

    /// <summary>Distance metric and dimension of the collection (null when it does not exist).</summary>
    public async Task<(int Dimension, string Distance)?> DescribeCollectionAsync(CancellationToken ct)
    {
        using var get = await http.GetAsync($"{Base}/collections/{Collection}", ct);
        if (get.StatusCode != HttpStatusCode.OK) return null;
        var info = await get.Content.ReadFromJsonAsync<JsonObject>(ct);
        var v = info?["result"]?["config"]?["params"]?["vectors"];
        return v is null ? null : (v["size"]?.GetValue<int>() ?? 0, v["distance"]?.GetValue<string>() ?? "");
    }

    /// <summary>Creates a Qdrant snapshot of the collection and downloads it to the given file (backup).</summary>
    public async Task<bool> SnapshotToAsync(string destination, CancellationToken ct)
    {
        using var r = await http.PostAsync($"{Base}/collections/{Collection}/snapshots?wait=true", null, ct);
        if (!r.IsSuccessStatusCode) return false;
        var json = await r.Content.ReadFromJsonAsync<JsonObject>(ct);
        var name = json?["result"]?["name"]?.GetValue<string>();
        if (name is null) return false;
        await using (var s = await http.GetStreamAsync($"{Base}/collections/{Collection}/snapshots/{name}", ct))
        await using (var f = File.Create(destination))
            await s.CopyToAsync(f, ct);
        using var del = await http.DeleteAsync($"{Base}/collections/{Collection}/snapshots/{name}", ct);
        return true;
    }

    private static async Task Ensure(HttpResponseMessage r, string what)
    {
        if (r.IsSuccessStatusCode) return;
        var body = await r.Content.ReadAsStringAsync();
        throw new HttpRequestException($"Qdrant {what} failed: {(int)r.StatusCode} {body[..Math.Min(300, body.Length)]}");
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnum();
}

/// <summary>In-memory vector store. TEST FAKE / degraded fallback only; not persisted.</summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private readonly Dictionary<long, (long SourceId, float[] V)> _points = new();
    public string Name => "in-memory (fake)";
    /// <summary>Chunk ids currently stored (tests).</summary>
    public IReadOnlyCollection<long> PointIds { get { lock (_points) return _points.Keys.ToList(); } }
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
                .Select(p => new VectorHit(p.Key, Core.Text.Fingerprints.Cosine(vector, p.Value.V)))
                .OrderByDescending(h => h.Score).Take(limit).ToList());
    }

    public Task<long> CountAsync(CancellationToken ct) { lock (_points) return Task.FromResult((long)_points.Count); }
    public Task DropAllAsync(CancellationToken ct) { lock (_points) _points.Clear(); return Task.CompletedTask; }
}
