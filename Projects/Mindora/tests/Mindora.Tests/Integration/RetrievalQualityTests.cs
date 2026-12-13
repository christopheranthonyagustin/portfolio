using System.Text.Json.Nodes;
using Mindora.App;
using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>
/// The 18-case regression matrix of the 2026-12-13 retrieval audit (artifacts/rag-audit/RETRIEVAL_QUALITY_AUDIT.md §13),
/// through the MCP search tool on a temporary vault and store. The candidate pool is made small (8) so that 20 chat
/// turns saturate it, as 4,133 chat chunks did on the real index. All data is synthetic (TEST).
/// </summary>
public class RetrievalQualityTests : IDisposable
{
    private const string Tech = "# Retrieval stack\n\nTEST. Mindora embeds passages with BGE-M3 through Ollama and stores the vectors in Qdrant 1.20.3. " +
        "Hybrid search fuses the BM25 and dense lists with RRF and then reranks them. The service runs on .NET 10 and uses SQLite FTS5 for keyword search.";

    private readonly TestEnv _env = new(c =>
    {
        c["Mindora:Retrieval:CandidatePool"] = "8";
        c["Mindora:Retrieval:TopK"] = "4";
    });
    public void Dispose() => _env.Dispose();

    private McpServer Server() => new(_env.Get<QueryEngine>(), _env.Get<Store>(), _env.Get<MindoraOptions>(), _env.Get<RetrievalTools>());

    private async Task Build()
    {
        _env.WriteNote("Projects/Tech/retrieval.md", Tech);
        _env.WriteNote("Projects/Tech/backups/restore-point-20261201/retrieval.md", Tech + "\n\nRestore point copy.");
        _env.WriteNote("Projects/Tech/setup-fil.md", "# Qdrant setup\n\nTEST. Paano mag-setup ng Qdrant sa laptop: i-download ang binary, tapos patakbuhin ito sa port 6333 bago i-index ang mga notes.");
        _env.WriteNote("Projects/Tech/receiver-current.md", "# Receiver\n\nTEST. The Mindora receiver listens on port 47821 on localhost.");
        _env.WriteNote("Projects/Old/receiver-2025.md", "# Receiver (old)\n\nTEST. The Mindora receiver listens on port 47900 on localhost.");
        _env.WriteNote("Projects/Home/devices.md", "# Devices\n\nTEST. The aircon is a Midea unit on the local network; the television has its own remote and a M35 mount.");
        var cap = _env.Get<CaptureService>();
        for (var i = 0; i < 10; i++)
        {
            cap.Receive(new CapturePayload
            {
                Provider = "chatgpt", ConversationId = "t" + i, Url = "https://chatgpt.com/c/t" + i, Title = "TEST chat " + i, Browser = "test",
                Turns =
                [
                    new CapturedTurn { Index = 0, Role = "user", Text = $"TEST {i}: is BGE-M3 (bge m3) good for Qdrant hybrid search with RRF and SQLite FTS5 on .NET 10?" },
                    new CapturedTurn { Index = 1, Role = "assistant", Text = $"TEST {i}: yes, BGE-M3 works with Qdrant; RRF fuses BM25 and dense results; m3 handles many languages." }
                ]
            });
            _env.Get<ConversationPublisher>().Publish("chatgpt", "t" + i);
        }
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var store = _env.Get<Store>();
        store.SetEvidenceStatus(store.GetSourceByIdentity("file:projects/old/receiver-2025.md")!.Id, EvidenceStatus.Outdated);
        store.SetEvidenceStatus(store.GetSourceByIdentity("file:projects/tech/receiver-current.md")!.Id, EvidenceStatus.Verified);
        await _env.Get<VectorIndexer>().IndexPendingAsync(default);
    }

    private async Task<JsonObject> Search(string query, bool includeChats = false)
    {
        var r = (await Server().HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "search", ["arguments"] = new JsonObject { ["query"] = query, ["include_chats"] = includeChats } }
        }.ToJsonString(), default))!;
        Assert.False(r["result"]!["isError"]!.GetValue<bool>(), r.ToJsonString());
        return JsonNode.Parse(r["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
    }

    private static List<string> Paths(JsonObject r) => r["results"]!.AsArray().Select(x => x!["path"]?.GetValue<string>() ?? x!["id"]!.GetValue<string>()).ToList();
    private static int Rank(JsonObject r, string path) => Paths(r).FindIndex(p => p.Replace('\\', '/').EndsWith(path, StringComparison.OrdinalIgnoreCase)) + 1;

    [Fact]
    public async Task Matrix_identifiers_tokens_phrases_and_language_find_the_right_note_with_chats_excluded()
    {
        await Build();
        var bge = await Search("BGE-M3");
        Assert.Equal(1, Rank(bge, "Tech/retrieval.md"));                                    // #2 hyphenated identifier
        Assert.InRange(Rank(await Search("bge m3"), "Tech/retrieval.md"), 1, 3);              // #3 split identifier
        foreach (var q in new[] { "bge-M3", "BGE-m3", "(BGE-M3)" })                           // #4 case, #13 punctuation
            Assert.Equal(1, Rank(await Search(q), "Tech/retrieval.md"));
        Assert.InRange(Rank(await Search("Qdrant"), "Tech/retrieval.md"), 1, 3);              // #1 single token
        Assert.InRange(Rank(await Search("Qdrant?!"), "Tech/retrieval.md"), 1, 3);            // #13 punctuation
        Assert.InRange(Rank(await Search("RRF"), "Tech/retrieval.md"), 1, 3);                 // #6 acronym
        Assert.InRange(Rank(await Search("how does Mindora combine BM25 and dense search"), "Tech/retrieval.md"), 1, 3);   // #8 natural language
        Assert.InRange(Rank(await Search("paano mag-setup ng Qdrant"), "Tech/setup-fil.md"), 1, 3);                        // #12 Filipino-English
        foreach (var q in new[] { ".NET 10", "Qdrant 1.20.3", "SQLite FTS5" })
            Assert.InRange(Rank(await Search(q), "Tech/retrieval.md"), 1, 3);
        // #9 long query: chat-heavy, still non-chat results
        var longQ = await Search("Mindora RAG architecture, retrieval pipeline, embeddings, vector database, hybrid search and reranking");
        Assert.NotEmpty(longQ["results"]!.AsArray());
        Assert.All(longQ["results"]!.AsArray(), x => Assert.False((x!["path"]?.GetValue<string>() ?? "").StartsWith("conv:")));
        // #7 exact phrase
        var phrase = await Search("\"hybrid search\"");
        Assert.All(phrase["results"]!.AsArray(), x => Assert.Contains("hybrid search", x!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(phrase["results"]!.AsArray());
    }

    [Fact]
    public async Task Matrix_chat_saturation_old_post_filter_finds_nothing_new_pre_filter_finds_the_note_and_diagnostics_say_why()
    {
        await Build();
        // Before (#10): the old path took the top 4×TopK of a chat-saturated pool and removed chats afterwards.
        var old = (await _env.Get<HybridRetriever>().HybridAsync("BGE-M3", 16, default)).Where(c => !RetrievalRequest.IsChat(c)).ToList();
        var r = await Search("BGE-M3");
        var d = r["diagnostics"]!;
        Assert.True(d["excluded_chat_candidates"]!.GetValue<int>() > 0);
        Assert.True(d["dense_executed"]!.GetValue<bool>());
        Assert.Equal("hybrid", d["execution"]!.GetValue<string>());
        Assert.False(d["keyword_only_fallback"]!.GetValue<bool>());
        Assert.Equal("found", d["outcome"]!.GetValue<string>());
        Assert.Equal("BGE-M3", d["identifiers"]![0]!.GetValue<string>());
        Assert.Contains("\"bge m3\"", d["fts_query"]!.GetValue<string>());
        Assert.True(Rank(r, "Tech/retrieval.md") >= 1);
        Assert.DoesNotContain(old, c => c.SourceUri.EndsWith("tech/retrieval.md", StringComparison.OrdinalIgnoreCase));
        // #11 include_chats=true still returns chat transcripts.
        var withChats = await Search("BGE-M3", includeChats: true);
        Assert.Contains(withChats["results"]!.AsArray(), x => (x!["path"]?.GetValue<string>() ?? "").StartsWith("conv:") || x!["id"] is not null && (x["title"]?.GetValue<string>() ?? "").Contains("TEST chat"));
        Assert.Equal(0, withChats["diagnostics"]!["excluded_chat_candidates"]!.GetValue<int>());
    }

    [Fact]
    public async Task Matrix_short_identifier_m3_keeps_matching_passages_and_rejects_unrelated_semantic_neighbours()
    {
        await Build();
        var r = await Search("m3");                                                            // #5
        Assert.InRange(Rank(r, "Tech/retrieval.md"), 1, 3);
        Assert.Equal(0, Rank(r, "Home/devices.md"));                                           // "M35" and "Midea" are not "m3"
        Assert.All(r["results"]!.AsArray(), x => Assert.Matches(@"(?i)(?<![a-z0-9])m3(?![a-z0-9])", x!["text"]!.GetValue<string>()));
        // False negative check: a short query whose term is present is never emptied by the rule.
        Assert.NotEmpty((await Search("Midea"))["results"]!.AsArray());
    }

    [Fact]
    public async Task Matrix_duplicates_conflicts_spelling_and_no_match()
    {
        await Build();
        var bge = await Search("BGE-M3");                                                      // #15
        var paths = Paths(bge).Select(p => p.Replace('\\', '/')).ToList();
        Assert.Single(paths, p => p.EndsWith("retrieval.md", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("restore-point", StringComparison.OrdinalIgnoreCase));
        var top = bge["results"]![0]!;
        Assert.Contains(top["also_in"]!.AsArray(), a => a!.GetValue<string>().Contains("restore-point"));
        Assert.True(bge["diagnostics"]!["duplicates_collapsed"]!.GetValue<int>() >= 1);

        var port = await Search("Mindora receiver port");                                     // #16
        Assert.True(Rank(port, "Tech/receiver-current.md") >= 1 && Rank(port, "Old/receiver-2025.md") >= 1, "both versions are kept");
        Assert.True(Rank(port, "Tech/receiver-current.md") < Rank(port, "Old/receiver-2025.md"), "Verified above Outdated");
        Assert.Contains(port["results"]!.AsArray(), x => x!["status"]!.GetValue<string>() == "Outdated");
        Assert.Equal("Conflicting", port["evidence"]!["sufficiency"]!.GetValue<string>());

        var typo = await Search("qdrnt");                                                      // #14: no fuzzy matching; no error
        Assert.NotNull(typo["diagnostics"]);
        var none = await Search("zzqxv-404 frobnicator");                                     // #18
        Assert.Empty(none["results"]!.AsArray());
        Assert.Contains("do not substitute memory", none["note"]!.GetValue<string>());
        Assert.Equal("NoRelevantEvidence", none["evidence"]!["sufficiency"]!.GetValue<string>());
    }

    [Fact]
    public async Task Matrix_dense_down_is_reported_as_keyword_only_fallback()
    {
        using var env = new TestEnv(c => c["Mindora:Qdrant:BaseUrl"] = "http://127.0.0.1:9", realOllamaAndQdrant: true);   // #17: nothing listens on port 9
        env.WriteNote("Projects/Tech/retrieval.md", Tech);
        await env.Get<IngestionPipeline>().ScanAsync(default);
        var server = new McpServer(env.Get<QueryEngine>(), env.Get<Store>(), env.Get<MindoraOptions>(), env.Get<RetrievalTools>());
        var r = (await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "search", ["arguments"] = new JsonObject { ["query"] = "Qdrant" } } }.ToJsonString(), default))!;
        var j = JsonNode.Parse(r["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.NotEmpty(j["results"]!.AsArray());
        Assert.True(j["diagnostics"]!["keyword_only_fallback"]!.GetValue<bool>());
        Assert.Equal("lexical_only_fallback", j["diagnostics"]!["execution"]!.GetValue<string>());
        Assert.False(j["diagnostics"]!["dense_executed"]!.GetValue<bool>());
        Assert.Contains(j["diagnostics"]!["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("keyword-only"));
    }
}
