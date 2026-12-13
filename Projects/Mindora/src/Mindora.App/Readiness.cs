using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;

namespace Mindora.App;

/// <summary>
/// Worker readiness for start-up checks, the tunnel supervisor and the restart acceptance test. Checks: database, vault,
/// MCP initialize and tool registration (in process, no audit row), keyword search and source fetch on the real index,
/// embeddings (Ollama) and the vector store (Qdrant). Optional dependencies make the state DEGRADED, not FAILED.
/// </summary>
public static class Readiness
{
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();
    public const int StartupGraceSeconds = 60;

    public sealed record Report(string State, long UptimeSeconds, string[] Tools, Dictionary<string, string> Components, List<string> Problems);

    public static async Task<Report> CheckAsync(IServiceProvider services, CancellationToken ct)
    {
        var o = services.GetRequiredService<MindoraOptions>();
        var store = services.GetRequiredService<Store>();
        var components = new Dictionary<string, string>();
        var problems = new List<string>();
        var failed = false;
        var degraded = false;
        void Fail(string k, string v) { components[k] = "FAILED: " + v; problems.Add(k + ": " + v); failed = true; }

        try { using var c = store.Db.Open(); components["sqlite"] = $"ok ({Db.Scalar<long>(c, "SELECT count(*) FROM chunks")} chunks)"; }
        catch (Exception e) { Fail("sqlite", e.Message); }
        if (Directory.Exists(o.VaultPath)) components["vault"] = "ok"; else Fail("vault", "not found: " + o.VaultPath);

        string[] tools = [];
        try
        {
            var mcp = new McpServer(services.GetRequiredService<Mindora.Core.Retrieval.QueryEngine>(), store, o, services.GetService<RetrievalTools>());
            var init = await mcp.HandleAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"readiness\",\"version\":\"1\"}}}", ct);
            components["mcp_initialize"] = init?["result"]?["protocolVersion"] is not null ? "ok" : "FAILED";
            if (init?["result"] is null) Fail("mcp_initialize", "no result");
            var list = await mcp.HandleAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", ct);
            tools = (list?["result"]?["tools"] as JsonArray)?.Select(t => t?["name"]?.ToString() ?? "").ToArray() ?? [];
            if (tools.Contains("search") && tools.Contains("fetch")) components["mcp_tools"] = $"ok ({tools.Length})"; else Fail("mcp_tools", "search/fetch not registered");
        }
        catch (Exception e) { Fail("mcp", e.Message); }

        try
        {
            var hit = store.LexicalSearch("mindora", 1, excludeChats: true).FirstOrDefault();
            if (hit is null) Fail("rag_search", "keyword search returned nothing");
            else
            {
                components["rag_search"] = "ok (keyword)";
                components["source_fetch"] = store.GetChunks([hit.ChunkId]).Count == 1 ? "ok" : "FAILED";
                if (components["source_fetch"] != "ok") Fail("source_fetch", "chunk not readable");
            }
        }
        catch (Exception e) { Fail("rag_search", e.Message); }

        try
        {
            var embedOk = await services.GetRequiredService<Mindora.Core.IEmbeddingProvider>().IsAvailableAsync(ct);
            components["ollama_embeddings"] = embedOk ? "ok" : "DEGRADED: unavailable, keyword-only search";
            var qdrantOk = await services.GetRequiredService<Mindora.Core.IVectorStore>().IsAvailableAsync(ct);
            components["qdrant"] = qdrantOk ? "ok" : "DEGRADED: unreachable, keyword-only search";
            if (!embedOk) problems.Add("ollama embeddings unavailable");
            if (!qdrantOk) problems.Add("qdrant unreachable");
            degraded = !embedOk || !qdrantOk;
        }
        catch (Exception e) { components["dependencies"] = "DEGRADED: " + e.Message; degraded = true; }

        var up = (long)Uptime.Elapsed.TotalSeconds;
        var state = failed ? (up < StartupGraceSeconds ? "STARTING" : "FAILED") : degraded ? (up < StartupGraceSeconds ? "STARTING" : "DEGRADED") : "HEALTHY";
        return new(state, up, tools, components, problems);
    }
}
