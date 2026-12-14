using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;
using Mindora.Core.Observability;

namespace Mindora.Infrastructure.Retrieval;

/// <summary>Which retrieval stages run: each can be benchmarked on its own.</summary>
public enum RetrievalMode
{
    /// <summary>FTS5/BM25 only.</summary>
    Lexical,
    /// <summary>Vector similarity only.</summary>
    Dense,
    /// <summary>Lexical + dense fused, no reranker.</summary>
    Hybrid,
    /// <summary>Lexical + dense fused, then reranked (production).</summary>
    HybridRerank
}

/// <summary>Every stage of one retrieval, with scores and timings (explain and evaluation).</summary>
public sealed record RetrievalTrace
{
    public required string Query { get; init; }
    public required RetrievalMode Mode { get; init; }
    public string FtsQuery { get; init; } = "";
    public IReadOnlyList<RetrievedChunk> Lexical { get; init; } = [];
    public IReadOnlyList<RetrievedChunk> Dense { get; init; } = [];
    public IReadOnlyList<RetrievedChunk> Fused { get; init; } = [];
    /// <summary>Final ranked list (all candidates, best first); callers take the top K.</summary>
    public IReadOnlyList<RetrievedChunk> Ranked { get; init; } = [];
    public bool DenseAvailable { get; init; }
    public string? DenseError { get; init; }
    public string FusionMethod { get; init; } = "";
    public string Reranker { get; init; } = "";
    public double LexicalMs { get; init; }
    public double EmbedMs { get; init; }
    public double VectorSearchMs { get; init; }
    public double FusionMs { get; init; }
    public double RerankMs { get; init; }
    public double TotalMs => LexicalMs + EmbedMs + VectorSearchMs + FusionMs + RerankMs;
    /// <summary>The query as received (before personal-vocabulary expansion).</summary>
    public string? OriginalQuery { get; init; }
    public int ExcludedChats { get; init; }
    public int ExcludedByFilter { get; init; }
    public int Reranked { get; init; }
    public int RejectedLowRelevance { get; init; }
    public int DuplicatesCollapsed { get; init; }
    public TermRarity? Rarity { get; init; }
}

/// <summary>Dense (Qdrant + Ollama) + lexical (FTS5/BM25) retrieval fused with RRF and reranked. Lexical-only when dense is down.</summary>
public sealed class HybridRetriever(Store store, IEmbeddingProvider embedder, IVectorStore vectors, RetrievalOptions options, ILogger<HybridRetriever> log) : IRetriever
{
    public bool DenseAvailable { get; private set; } = true;
    public RetrievalOptions Options => options;

    public async Task<List<RetrievedChunk>> HybridAsync(string query, int topK, CancellationToken ct) =>
        (await TraceAsync(query, options.Reranker == Fusion.NoReranker ? RetrievalMode.Hybrid : RetrievalMode.HybridRerank, ct)).Ranked.Take(topK).ToList();

    /// <summary>Runs the requested stages and returns every intermediate list. Production retrieval is <see cref="RetrievalMode.HybridRerank"/>.</summary>
    public async Task<RetrievalTrace> TraceAsync(string query, RetrievalMode mode, CancellationToken ct, RetrievalRequest? request = null)
    {
        var t0 = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        var req = request ?? RetrievalRequest.All;
        var original = query;
        var personal = Core.Retrieval.PersonalVocabulary.IsPersonalField(query);
        query = Core.Retrieval.PersonalVocabulary.Expand(query);
        // Paraphrase vocabulary (remediation 2026-12-14, P3/P7A): documentation terms for lexical search and the reranker only;
        // the dense query stays as written.
        var lexicalQuery = Core.Retrieval.RetrievalVocabulary.Expand(query);
        var pool = options.CandidatePool;
        var over = Math.Max(1, options.ExclusionOverfetch);
        int excludedChats = 0, excludedFilter = 0;
        // Fix 1 (2026-12-13): excluded passages (chat transcripts, folder/type filters) are removed BEFORE candidate selection,
        // so they cannot fill the pool. Chat exclusion is a SQL condition; other filters over-fetch, filter, then cut to the pool.
        List<RetrievedChunk> lexical = [];
        if (mode != RetrievalMode.Dense)
        {
            if (req.ExcludeChats)
                excludedChats += store.LexicalSearch(lexicalQuery, pool, columnWeights: options.LexicalColumnWeights).Count(RetrievalRequest.IsChat);
            var raw = store.LexicalSearch(lexicalQuery, req.Exclude is null ? pool : pool * over, columnWeights: options.LexicalColumnWeights, excludeChats: req.ExcludeChats);
            lexical = raw.Where(c => !req.Excludes(c)).Take(pool).ToList();
            excludedFilter += raw.Take(pool).Count(req.Excludes);
            for (var i = 0; i < lexical.Count; i++) lexical[i].LexicalRank = i + 1;
        }
        var lexMs = sw.Elapsed.TotalMilliseconds;

        List<RetrievedChunk> dense = [];
        double embedMs = 0, searchMs = 0;
        string? denseError = null;
        if (mode != RetrievalMode.Lexical)
        {
            (dense, embedMs, searchMs, denseError) = await DenseAsync(query, req.Any ? pool * over : pool, ct);
            if (req.Any)
            {
                var head = dense.Take(pool).ToList();
                excludedChats += head.Count(c => req.ExcludeChats && RetrievalRequest.IsChat(c));
                excludedFilter += head.Count(c => !(req.ExcludeChats && RetrievalRequest.IsChat(c)) && req.Excludes(c));
                dense = dense.Where(c => !req.Excludes(c)).Take(pool).ToList();
                for (var i = 0; i < dense.Count; i++) dense[i].DenseRank = i + 1;
            }
        }

        sw.Restart();
        List<RetrievedChunk> fused;
        var method = mode is RetrievalMode.Lexical or RetrievalMode.Dense ? "single list" : options.FusionMethod;
        if (mode == RetrievalMode.Lexical) fused = Fusion.ReciprocalRank([lexical], options.RrfK);
        else if (mode == RetrievalMode.Dense) fused = Fusion.ReciprocalRank([dense], options.RrfK);
        else if (options.FusionMethod == Fusion.Linear) fused = Fusion.LinearCombination(dense, lexical, options.DenseWeight, options.LexicalWeight);
        else if (options.FusionMethod == Fusion.Rrf) fused = Fusion.ReciprocalRank([dense, lexical], options.RrfK, [options.DenseWeight, options.LexicalWeight]);
        else throw new ArgumentException($"Unknown fusion method '{options.FusionMethod}' (known: {Fusion.Rrf}, {Fusion.Linear}).");
        var fusionMs = sw.Elapsed.TotalMilliseconds;
        var fusedSnapshot = fused.Select(f => f with { }).ToList();

        sw.Restart();
        var reranker = mode == RetrievalMode.HybridRerank ? options.Reranker : Fusion.NoReranker;
        TermRarity? rarity = null;
        if (options.TermRarityWeighting) try { rarity = store.TermRarity(QueryNormalizer.Normalize(Core.Retrieval.RetrievalVocabulary.Expand(original)).Terms, req.ExcludeChats); } catch (Exception) { }
        var ranked = Fusion.Rerank(lexicalQuery, fused, reranker, options.RerankDepth, rarity);
        var reranked = ranked.Count;
        var rejected = 0;
        var topics = personal ? OwnerTopic.None : OwnerQuestions.Topics(query);
        // Fix 4: a short keyword query keeps only passages that contain one of its terms (personal-record questions are
        // answered by the owner's records below, whose wording differs from the question).
        if (options.ShortQueryTermFloor && !personal && topics == OwnerTopic.None)
            ranked = RetrievalQuality.ApplyShortQueryFloor(QueryNormalizer.Normalize(original), ranked, out rejected);
        if (personal) ranked = OwnerRecordsFirst(query, ranked);
        else if (topics != OwnerTopic.None) ranked = OwnerSourcesFirst(query, ranked, topics);
        if (req.Any) ranked = ranked.Where(c => !req.Excludes(c)).ToList();
        // Fix 5: near-identical passages share one result slot; nothing stored is removed.
        ranked = RetrievalQuality.CollapseDuplicates(ranked, options.ResultDedupThreshold, out var collapsed);
        var rerankMs = sw.Elapsed.TotalMilliseconds;
        TraceStages(t0, mode, lexical, dense, fusedSnapshot, ranked, lexMs, embedMs, searchMs, fusionMs, rerankMs, denseError, method, reranker, reranked, rejected, collapsed, excludedChats, excludedFilter);

        return new RetrievalTrace
        {
            Query = query, OriginalQuery = original, Mode = mode, FtsQuery = Store.ToFtsQuery(lexicalQuery), Lexical = lexical, Dense = dense, Fused = fusedSnapshot, Ranked = ranked,
            DenseAvailable = DenseAvailable, DenseError = denseError, FusionMethod = method, Reranker = reranker,
            LexicalMs = lexMs, EmbedMs = embedMs, VectorSearchMs = searchMs, FusionMs = fusionMs, RerankMs = rerankMs,
            ExcludedChats = excludedChats, ExcludedByFilter = excludedFilter, Reranked = reranked, RejectedLowRelevance = rejected, DuplicatesCollapsed = collapsed, Rarity = rarity
        };
    }

    /// <summary>Hybrid retrieval with exclusions applied before candidate selection, plus its diagnostic account (fixes 1 and 2).</summary>
    public async Task<RetrievalResult> HybridDetailedAsync(string query, int topK, RetrievalRequest request, CancellationToken ct)
    {
        var mode = options.Reranker == Fusion.NoReranker ? RetrievalMode.Hybrid : RetrievalMode.HybridRerank;
        var t = await TraceAsync(query, mode, ct, request);
        var chunks = t.Ranked.Take(topK).ToList();
        return new(chunks, Diagnose(t, chunks.Count));
    }

    /// <summary>The diagnostic account of a trace. "hybrid" is reported only when the dense stage actually ran.</summary>
    public static RetrievalDiagnostics Diagnose(RetrievalTrace t, int final)
    {
        var nq = QueryNormalizer.Normalize(t.OriginalQuery ?? t.Query);
        var denseRan = t.Mode != RetrievalMode.Lexical && t.DenseError is null;
        var d = new RetrievalDiagnostics
        {
            Query = nq.Original, NormalizedQuery = nq.Normalized, Identifiers = nq.Identifiers.Select(i => i.Original).ToList(), Strategy = "Hybrid",
            FtsQuery = t.FtsQuery, LexicalCandidates = t.Lexical.Count, DenseCandidates = t.Dense.Count, ExcludedChatCandidates = t.ExcludedChats,
            ExcludedByFilter = t.ExcludedByFilter, CandidatesAfterFiltering = t.Lexical.Count + t.Dense.Count, FusedCandidates = t.Fused.Count,
            RerankedCandidates = t.Reranked, RejectedLowRelevance = t.RejectedLowRelevance, DuplicatesCollapsed = t.DuplicatesCollapsed, FinalResults = final, TermDocumentFrequency = t.Rarity?.DocumentFrequency.ToDictionary(),
            DenseExecuted = t.Mode == RetrievalMode.Lexical ? false : denseRan, DenseError = t.DenseError,
            KeywordOnlyFallback = t.Mode != RetrievalMode.Lexical && !denseRan, Fusion = t.FusionMethod, Reranker = t.Reranker, LatencyMs = Math.Round(t.TotalMs, 1)
        };
        if (d.KeywordOnlyFallback) d.Warnings.Add("dense retrieval did not run (" + (t.DenseError ?? "unavailable") + "): keyword-only results");
        if (t.RejectedLowRelevance > 0) d.Warnings.Add($"{t.RejectedLowRelevance} passage(s) rejected: they contain none of the query's terms (short-query rule)");
        return d;
    }

    /// <summary>
    /// "My birthday", "my address": the owner's own CV or profile answers these, not a GPS manual that mentions "address".
    /// Passages of the owner's personal records that match the question go first (in lexical order). Passages of
    /// someone else's CV or profile (a client's portfolio inside a project folder) are dropped: they are never "mine".
    /// </summary>
    private List<RetrievedChunk> OwnerRecordsFirst(string query, List<RetrievedChunk> ranked)
    {
        var records = store.PersonalRecordSources(options.OwnerName).ToHashSet();
        if (records.Count == 0) return ranked;
        var own = store.LexicalSearch(query, 8, records, options.LexicalColumnWeights);
        // On the same scale as the ranked list (BM25 scores are not): level with the best passage found otherwise.
        var top = Math.Max(ranked.FirstOrDefault()?.Score ?? 0, options.MinEvidenceScore);
        foreach (var o in own) { o.Score = top; o.Retriever = "lexical (owner's personal record)"; }
        bool SomeoneElses(RetrievedChunk c) => !records.Contains(c.SourceId)
            && c.Kind is SourceKind.Document or SourceKind.VaultNote
            && (Core.Retrieval.PersonalVocabulary.LooksLikePersonalRecord(c.SourceUri) || Core.Retrieval.PersonalVocabulary.LooksLikePersonalRecord(c.Title));
        // A personal field is answered by the record itself. Notes, test reports and AI conversations that talk about the
        // record ("the birthday is in the CV") are not the record, and on the real vault they crowded it out (2026-12-06).
        if (own.Count > 0) return own;
        return ranked.Where(r => !SomeoneElses(r)).ToList();
    }

    /// <summary>
    /// A question about the owner's career, credentials, skills or education: the owner's CV or profile passages that match
    /// the question join the candidates (they may not have made the pool), then every passage is weighted by where it comes
    /// from (<see cref="OwnerQuestions.Weight"/>). Nothing is removed.
    /// </summary>
    private List<RetrievedChunk> OwnerSourcesFirst(string query, List<RetrievedChunk> ranked, OwnerTopic topics)
    {
        var records = store.PersonalRecordSources(options.OwnerName).ToHashSet();
        if (records.Count > 0 && (topics & (OwnerTopic.Career | OwnerTopic.Skills | OwnerTopic.Education | OwnerTopic.Records)) != 0)
        {
            var seen = ranked.Select(r => r.ChunkId).ToHashSet();
            var floor = Math.Max(ranked.Count > 0 ? ranked.Average(r => r.Score) : 0, options.MinEvidenceScore);
            foreach (var o in store.LexicalSearch(query, 6, records, options.LexicalColumnWeights).Where(o => seen.Add(o.ChunkId)))
            {
                o.Score = floor;
                o.Retriever = "lexical (owner's personal record)";
                ranked.Add(o);
            }
        }
        var reordered = OwnerQuestions.Reorder(ranked, topics);
        // "What is on my CV?" names the record itself: its passages come first, everything else follows in weighted order.
        if (records.Count > 0 && OwnerQuestions.NamesPersonalRecord(query))
        {
            var top = reordered.FirstOrDefault()?.Score ?? 0;
            var own = reordered.Where(r => records.Contains(r.SourceId)).ToList();
            foreach (var o in own) o.Score = Math.Max(o.Score, top);
            return own.Concat(reordered.Where(r => !records.Contains(r.SourceId))).ToList();
        }
        return reordered;
    }

    /// <summary>Phoenix investigation (2026-12-14): one child span per retrieval stage, with the durations the stages measured
    /// themselves (lexical FTS5/BM25, query embedding, Qdrant search, fusion, rerank and filters). No-op when tracing is off.</summary>
    private static void TraceStages(DateTime t0, RetrievalMode mode, List<RetrievedChunk> lexical, List<RetrievedChunk> dense, List<RetrievedChunk> fused, List<RetrievedChunk> ranked,
        double lexMs, double embedMs, double searchMs, double fusionMs, double rerankMs, string? denseError, string method, string reranker, int reranked, int rejected, int collapsed, int excludedChats, int excludedFilter)
    {
        if (!MindoraTelemetry.Active) return;
        var t = t0;
        if (mode != RetrievalMode.Dense)
            MindoraTelemetry.Completed("mindora.retrieve.lexical", MindoraTelemetry.Retriever, t, lexMs, a =>
            {
                a.SetTag("mindora.retrieval.engine", "sqlite-fts5-bm25");
                a.SetTag("mindora.retrieval.excluded_chats", excludedChats);
                a.SetTag("mindora.retrieval.excluded_by_filter", excludedFilter);
                a.SetDocuments("retrieval.documents", lexical);
            });
        t = t.AddMilliseconds(lexMs);
        if (mode != RetrievalMode.Lexical)
        {
            MindoraTelemetry.Completed("mindora.retrieve.embed_query", MindoraTelemetry.Embedding, t, embedMs, a =>
            {
                a.SetTag("embedding.model_name", "ollama");
                if (denseError is not null) { a.SetStatus(ActivityStatusCode.Error, "dense retrieval unavailable"); a.SetTag("mindora.retrieval.dense_error", TelemetryRedaction.Redact(denseError)); }
            });
            t = t.AddMilliseconds(embedMs);
            MindoraTelemetry.Completed("mindora.retrieve.dense", MindoraTelemetry.Retriever, t, searchMs, a =>
            {
                a.SetTag("mindora.retrieval.engine", "qdrant");
                a.SetTag("mindora.retrieval.executed", denseError is null);
                a.SetTag("mindora.retrieval.fallback", denseError is null ? "none" : "lexical-only");
                if (denseError is not null) a.SetStatus(ActivityStatusCode.Error, "dense retrieval unavailable");
                a.SetDocuments("retrieval.documents", dense);
            });
            t = t.AddMilliseconds(searchMs);
        }
        MindoraTelemetry.Completed("mindora.retrieve.fusion", MindoraTelemetry.Chain, t, fusionMs, a =>
        {
            a.SetTag("mindora.fusion.method", method);
            a.SetTag("mindora.fusion.candidates_in", lexical.Count + dense.Count);
            a.SetTag("mindora.fusion.candidates_out", fused.Count);
            a.SetDocuments("retrieval.documents", fused);
        });
        t = t.AddMilliseconds(fusionMs);
        MindoraTelemetry.Completed("mindora.retrieve.rerank", MindoraTelemetry.Reranker, t, rerankMs, a =>
        {
            a.SetTag("reranker.model_name", reranker);
            a.SetTag("mindora.rerank.reranked", reranked);
            a.SetTag("mindora.rerank.rejected_low_relevance", rejected);
            a.SetTag("mindora.rerank.duplicates_collapsed", collapsed);
            a.SetTag("mindora.rerank.results", ranked.Count);
            a.SetDocuments("reranker.output_documents", ranked);
        });
    }

    public async Task<List<RetrievedChunk>> DirectLookupAsync(string query, int topK, CancellationToken ct)
    {
        // Quoted phrase → exact phrase search; tag → notes with the tag; file/note name → that note's chunks.
        var phrase = System.Text.RegularExpressions.Regex.Match(query, "[\"“](?<p>[^\"”]{3,})[\"”]");
        var results = new List<RetrievedChunk>();
        if (phrase.Success)
        {
            var p = phrase.Groups["p"].Value;
            results = store.LexicalSearch(p, options.CandidatePool, columnWeights: options.LexicalColumnWeights).Where(c => c.Text.Contains(p, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var tag = System.Text.RegularExpressions.Regex.Match(query, @"#(?<t>[\p{L}_][\p{L}\p{N}_/\-]*)");
        if (tag.Success) results.AddRange(ChunksOfSources(store.SourcesWithTag(tag.Groups["t"].Value)));
        var name = System.Text.RegularExpressions.Regex.Match(query, @"(?:note|file|page|document)\s+(?<n>.+)$|(?<n>[\w\- ]+)\.(md|pdf|docx|xlsx|txt|html?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (name.Success) results.AddRange(ChunksOfSources(store.SourcesWithTitleLike(name.Groups["n"].Value.Trim(' ', '"', '\''), 5)));
        foreach (var r in results) r.Retriever = "direct";
        var fused = Fusion.ReciprocalRank([results], options.RrfK);
        await Task.CompletedTask;
        return Fusion.Rerank(query, fused, options.Reranker).Take(topK).ToList();
    }

    public async Task<List<RetrievedChunk>> GraphAsync(string query, int topK, CancellationToken ct)
    {
        var seeds = await HybridAsync(query, Math.Max(4, topK / 2), ct);
        var seedSources = seeds.Select(s => s.SourceId).Distinct().ToList();
        var neighbors = store.Neighbors(seedSources, 30);
        var neighborIds = neighbors.Select(n => n.SourceId).Distinct().ToList();
        var related = neighborIds.Count == 0 ? [] : store.LexicalSearch(query, options.CandidatePool, neighborIds, options.LexicalColumnWeights);
        if (related.Count == 0) related = ChunksOfSources(neighborIds.Take(5)).Take(10).ToList();
        foreach (var r in related)
        {
            r.Retriever = "graph:" + string.Join(",", neighbors.Where(n => n.SourceId == r.SourceId).Select(n => n.Via).Distinct().Take(2));
        }
        var fused = Fusion.ReciprocalRank([seeds, related], options.RrfK);
        return Fusion.Rerank(query, fused, options.Reranker).Take(topK).ToList();
    }

    /// <summary>The whole section a chunk belongs to (all chunks of the source with the same heading path), for parent expansion.</summary>
    public RetrievedChunk? ParentOf(RetrievedChunk chunk)
    {
        if (chunk.Section is null) return null;
        var siblings = store.ChunksForSource(chunk.SourceId).Where(c => c.Section == chunk.Section).OrderBy(c => c.Ordinal).ToList();
        if (siblings.Count <= 1) return null;
        return chunk with { Text = string.Join("\n\n", siblings.Select(s => s.Text)), ChunkId = chunk.ChunkId };
    }

    private List<RetrievedChunk> ChunksOfSources(IEnumerable<long> sourceIds)
    {
        var ids = sourceIds.SelectMany(s => store.ChunksForSource(s).Take(3).Select(c => c.Id)).ToList();
        return store.GetChunks(ids);
    }

    private async Task<(List<RetrievedChunk> Hits, double EmbedMs, double SearchMs, string? Error)> DenseAsync(string query, int limit, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (!await vectors.IsAvailableAsync(ct) || !await embedder.IsAvailableAsync(ct))
            {
                DenseAvailable = false;
                return ([], 0, 0, "vector store or embedding model not available");
            }
            sw.Restart();
            var v = (await embedder.EmbedAsync([query], ct))[0];
            var embedMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var hits = await vectors.SearchAsync(v, limit, ct);
            var searchMs = sw.Elapsed.TotalMilliseconds;
            var chunks = store.GetChunks(hits.Select(h => h.ChunkId)).ToDictionary(c => c.ChunkId);
            DenseAvailable = true;
            var rank = 0;
            return (hits.Where(h => chunks.ContainsKey(h.ChunkId)).Select(h =>
            {
                var c = chunks[h.ChunkId];
                c.DenseScore = h.Score;
                c.Score = h.Score;
                c.Retriever = "dense";
                c.DenseRank = ++rank;
                return c;
            }).ToList(), embedMs, searchMs, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("Dense retrieval unavailable, using lexical only: {Message}", e.Message);
            DenseAvailable = false;
            return ([], 0, 0, e.Message);
        }
    }
}