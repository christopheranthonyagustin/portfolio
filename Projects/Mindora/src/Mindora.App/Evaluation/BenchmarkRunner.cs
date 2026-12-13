using System.Diagnostics;
using Mindora.Core;
using Mindora.Core.Evaluation;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.App.Evaluation;

public static class Suites
{
    public const string Lexical = "lexical";
    public const string Dense = "dense";
    public const string Hybrid = "hybrid";
    public const string HybridRerank = "hybrid-rerank";
    public const string Routing = "routing";
    public const string Rewriting = "rewriting";
    public const string Context = "context";
    public const string EndToEnd = "end-to-end";
    /// <summary>Questions with no answer in the corpus, retrieved like production (results, not a selectable suite).</summary>
    public const string NoAnswer = "no-answer";
    public static readonly string[] Ranking = [Lexical, Dense, Hybrid, HybridRerank];
    public static readonly string[] All = [Lexical, Dense, Hybrid, HybridRerank, Routing, Rewriting, Context, EndToEnd];
}

/// <summary>One retrieved chunk as recorded in the results (no chunk text: results and reports never hold note content).</summary>
public sealed record RankedHit(int Rank, string Source, string? Section, int? Page, string? Sheet, double Score, int[] Judgments);

/// <summary>Result of one query in one suite.</summary>
public sealed record QueryOutcome
{
    public required string QueryId { get; init; }
    public required string Suite { get; init; }
    public required string Category { get; init; }
    public required string Type { get; init; }
    public QueryMetrics? Metrics { get; init; }
    public Dictionary<string, double> Measures { get; init; } = [];
    public double LatencyMs { get; init; }
    public IReadOnlyList<RankedHit> Top { get; init; } = [];
    /// <summary>Why the query failed its suite's expectation (null = passed / not applicable).</summary>
    public string? Failure { get; init; }
}

/// <summary>A dataset problem found at run time (for example a judgment no chunk in the index can satisfy).</summary>
public sealed record DatasetIssue(string QueryId, string Issue);

public sealed record BenchmarkResult
{
    public required IReadOnlyList<QueryOutcome> Outcomes { get; init; }
    public required IReadOnlyList<DatasetIssue> Issues { get; init; }
    public Dictionary<string, string> Resources { get; init; } = [];
}

/// <summary>
/// Runs the benchmark suites over one isolated evaluation index. The four ranking suites come from a single traced
/// retrieval per query: the lexical list is exactly the BM25-only ranking, the dense list the vector-only ranking, the
/// fused list the hybrid ranking without a reranker, and the final list the production hybrid+rerank ranking.
/// </summary>
public sealed class BenchmarkRunner(EvalIndex index, BenchmarkDataset dataset, ISet<string> suites, IChatModel? generator, Action<string>? progress = null)
{
    private readonly Dictionary<string, string> _categoryCache = new();

    public async Task<BenchmarkResult> RunAsync(CancellationToken ct)
    {
        var outcomes = new List<QueryOutcome>();
        var issues = new List<DatasetIssue>();
        var store = index.Store;
        var retriever = index.Retriever;
        var options = index.Config.Retrieval;
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var alloc0 = GC.GetTotalAllocatedBytes();
        var sw = Stopwatch.StartNew();

        // Dataset health: judgments that nothing in this index can satisfy are reported, never silently dropped.
        foreach (var q in dataset.Queries)
            foreach (var j in q.Relevant)
            {
                var src = store.GetSourceByIdentity(j.SourceIdentity);
                if (src is null) { issues.Add(new(q.Id, $"source not in the index: {j.Source}")); continue; }
                if (src.LinkedToSourceId is { } to) { issues.Add(new(q.Id, $"source is a duplicate linked to '{store.GetSource(to)?.Identity}' and is not searchable: {j.Source}")); continue; }
                if (!store.ChunksForSource(src.Id).Any(c => j.IsSatisfiedBy(src.Identity, c.Section, c.Text)))
                    issues.Add(new(q.Id, $"no chunk satisfies judgment {j} (section or phrase not found in the indexed text)"));
            }

        var n = 0;
        foreach (var q in dataset.Queries)
        {
            ct.ThrowIfCancellationRequested();
            if (++n % 10 == 0) progress?.Invoke($"  {n}/{dataset.Queries.Count} queries");
            var category = CategoryOf(q);
            QueryOutcome Make(string suite) => new() { QueryId = q.Id, Suite = suite, Category = category, Type = q.Type };

            RetrievalTrace? trace = null;
            if (suites.Overlaps(Suites.Ranking) || suites.Contains(Suites.Context))
                trace = await retriever.TraceAsync(q.Query, RetrievalMode.HybridRerank, ct);

            if (trace is not null && q.Type != QueryTypes.Negative)
            {
                var lists = new (string Suite, IReadOnlyList<RetrievedChunk> List, double Ms)[]
                {
                    (Suites.Lexical, trace.Lexical, trace.LexicalMs),
                    (Suites.Dense, trace.Dense, trace.EmbedMs + trace.VectorSearchMs),
                    (Suites.Hybrid, trace.Fused, trace.LexicalMs + trace.EmbedMs + trace.VectorSearchMs + trace.FusionMs),
                    (Suites.HybridRerank, trace.Ranked, trace.TotalMs)
                };
                foreach (var (suite, list, ms) in lists.Where(l => suites.Contains(l.Suite)))
                {
                    var judged = Judge(q, list);
                    var m = RankingMetrics.Compute(judged);
                    outcomes.Add(Make(suite) with
                    {
                        Metrics = m, LatencyMs = ms, Top = Hits(q, list, 10),
                        Measures = suite == Suites.HybridRerank ? new() { ["rerank_ms"] = trace.RerankMs } : suite == Suites.Dense ? new() { ["embed_ms"] = trace.EmbedMs, ["vector_search_ms"] = trace.VectorSearchMs } : [],
                        Failure = m.Recall10 < 1 ? $"missed {q.Relevant.Count - (int)Math.Round(m.Recall10 * q.Relevant.Count)}/{q.Relevant.Count} expected evidence in top 10" + (m.Mrr10 == 0 ? " (nothing relevant in top 10)" : "") : null
                    });
                }
            }
            else if (trace is not null && suites.Contains(Suites.HybridRerank))
            {
                // Negative query: nothing should count as evidence.
                var top = trace.Ranked.FirstOrDefault();
                var graded = trace.Ranked.Take(options.TopK).Count(c => c.Score >= options.MinEvidenceScore);
                outcomes.Add(Make(Suites.NoAnswer) with
                {
                    LatencyMs = trace.TotalMs, Top = Hits(q, trace.Ranked, 5),
                    Measures = new() { ["top_score"] = top?.Score ?? 0, ["graded_evidence"] = graded },
                    Failure = graded > 0 ? $"{graded} chunk(s) passed the evidence threshold for a question with no answer in the corpus" : null
                });
            }

            if (suites.Contains(Suites.Routing) && q.ExpectedStrategy is { } expected)
            {
                var route = QueryRouter.Route(q.Query, store.TitleOrAliasMentioned);
                var got = StrategyName(route.Strategy);
                outcomes.Add(Make(Suites.Routing) with
                {
                    Measures = new() { ["correct"] = got == expected ? 1 : 0 },
                    Failure = got == expected ? null : $"routed to {got}, expected {expected} ({route.Reason})"
                });
            }

            if (suites.Contains(Suites.Rewriting) && q.Type != QueryTypes.Negative)
                outcomes.Add(await RewritingAsync(q, category, trace, ct));

            if (suites.Contains(Suites.Context) && trace is not null && q.Type != QueryTypes.Negative)
            {
                var graded = trace.Ranked.Take(options.TopK).Where(c => c.Score >= options.MinEvidenceScore).ToList();
                var ctxOptions = new ContextOptions(options.ContextCharBudget, options.ContextDedupThreshold, options.ContextParentExpansion);
                var assembled = ContextAssembler.Assemble(graded, ctxOptions, retriever.ParentOf);
                var e = ContextMetrics.Evaluate(q, graded, assembled);
                var measures = new Dictionary<string, double>
                {
                    ["evidence_coverage"] = e.EvidenceCoverage, ["context_relevance"] = e.ContextRelevance, ["redundant_chunks"] = e.RedundantChunks,
                    ["provenance_complete"] = e.ProvenanceComplete, ["budget_use"] = e.BudgetUse, ["estimated_tokens"] = e.EstimatedTokens,
                    ["chunks"] = e.Chunks, ["truncation_losses"] = e.TruncationLosses, ["retrieval_misses"] = e.RetrievalMisses
                };
                if (e.ConflictsPreserved is { } cp) measures["conflicts_preserved"] = cp ? 1 : 0;
                var section = SectionCompleteness(q, assembled);
                if (section is { } sc) measures["parent_section_included"] = sc;
                var failure = new List<string>();
                if (e.TruncationLosses > 0) failure.Add($"{e.TruncationLosses} required evidence cut by the context budget");
                if (e.RetrievalMisses > 0) failure.Add($"{e.RetrievalMisses} required evidence not retrieved/graded");
                if (e.ConflictsPreserved == false) failure.Add("a conflicting source is missing from the context");
                if (e.RedundantChunks > 0) failure.Add($"{e.RedundantChunks} redundant chunk(s)");
                outcomes.Add(Make(Suites.Context) with { Measures = measures, Failure = failure.Count == 0 ? null : string.Join("; ", failure) });
            }

            if (suites.Contains(Suites.EndToEnd))
                outcomes.Add(await EndToEndAsync(q, category, ct));
        }

        proc.Refresh();
        return new BenchmarkResult
        {
            Outcomes = outcomes, Issues = issues,
            Resources = new()
            {
                ["run_seconds"] = sw.Elapsed.TotalSeconds.ToString("F1"),
                ["cpu_seconds"] = (proc.TotalProcessorTime - cpu0).TotalSeconds.ToString("F1"),
                ["allocated_mb"] = ((GC.GetTotalAllocatedBytes() - alloc0) / 1048576.0).ToString("F0"),
                ["peak_working_set_mb"] = (proc.PeakWorkingSet64 / 1048576.0).ToString("F0"),
                ["index_build_seconds"] = index.Stats.BuildSeconds.ToString("F1"),
                ["embedding_seconds"] = index.Stats.EmbedSeconds.ToString("F1"),
                ["chunks_embedded"] = index.Stats.Embedded.ToString(),
                ["embeddings_reused"] = index.Stats.EmbeddingsSeeded.ToString()
            }
        };
    }

    private async Task<QueryOutcome> RewritingAsync(BenchmarkQuery q, string category, RetrievalTrace? original, CancellationToken ct)
    {
        var retriever = index.Retriever;
        original ??= await retriever.TraceAsync(q.Query, RetrievalMode.HybridRerank, ct);
        var baseRecall = RankingMetrics.RecallAt(Judge(q, original.Ranked), 10);
        var rewritten = QueryEngine.Reformulate(q.Query);
        var rw = await retriever.TraceAsync(rewritten, RetrievalMode.HybridRerank, ct);
        var rwRecall = RankingMetrics.RecallAt(Judge(q, rw.Ranked), 10);
        // Decomposition: sub-queries retrieved separately and fused (what the agentic route does).
        var subs = QueryEngine.Decompose(q.Query);
        var lists = new List<IReadOnlyList<RetrievedChunk>>();
        foreach (var s in subs) lists.Add((await retriever.TraceAsync(s, RetrievalMode.HybridRerank, ct)).Ranked.Take(10).ToList());
        var decomposed = Fusion.ReciprocalRank(lists, index.Config.Retrieval.RrfK);
        var dRecall = RankingMetrics.RecallAt(Judge(q, decomposed), 10);
        return new QueryOutcome
        {
            QueryId = q.Id, Suite = Suites.Rewriting, Category = category, Type = q.Type,
            Measures = new()
            {
                ["recall10_original"] = baseRecall, ["recall10_rewritten"] = rwRecall, ["recall10_decomposed"] = dRecall,
                ["rewrite_delta"] = rwRecall - baseRecall, ["decompose_delta"] = dRecall - baseRecall, ["sub_queries"] = subs.Count
            },
            Failure = rwRecall < baseRecall ? $"keyword rewrite '{rewritten}' lowers Recall@10 {baseRecall:P0} → {rwRecall:P0}" : null
        };
    }

    private async Task<QueryOutcome> EndToEndAsync(BenchmarkQuery q, string category, CancellationToken ct)
    {
        var o = index.Config.Retrieval;
        var engine = new QueryEngine(index.Retriever, generator, o, index.Get<AgenticOptions>(), index.Store.TitleOrAliasMentioned, index.Retriever.ParentOf);
        var sw = Stopwatch.StartNew();
        var a = await engine.AskAsync(q.Query, ct);
        var ms = sw.Elapsed.TotalMilliseconds;
        var m = new Dictionary<string, double> { ["abstained"] = a.InsufficientEvidence ? 1 : 0, ["llm_calls"] = a.LlmCalls, ["retrieval_calls"] = a.RetrievalCalls };
        // Answerability probe: do the graded evidence chunks mention every content word of the question?
        var probe = Answerability.Assess(q.Query, a.Evidence);
        m["term_coverage"] = probe.Coverage;
        m["all_terms_covered"] = probe.AllCovered ? 1 : 0;
        string? failure;
        if (q.Type == QueryTypes.Negative)
        {
            m["correct_abstention"] = a.InsufficientEvidence ? 1 : 0;
            failure = a.InsufficientEvidence ? null : $"answered with {a.Citations.Count} citation(s) although the corpus holds no answer";
        }
        else
        {
            var required = q.Relevant.Where(j => j.Required).ToList();
            var covered = required.Count(j => a.Evidence.Any(j.IsSatisfiedBy));
            var citedRelevant = a.Citations.Count(c => a.Evidence.FirstOrDefault(e => e.ChunkId == c.ChunkId) is { } e && q.Relevant.Any(j => j.IsSatisfiedBy(e)));
            m["evidence_coverage"] = required.Count == 0 ? 1 : (double)covered / required.Count;
            m["citation_precision"] = a.Citations.Count == 0 ? 0 : (double)citedRelevant / a.Citations.Count;
            m["grounded"] = a.GroundingValidated && !a.InsufficientEvidence ? 1 : 0;
            m["false_abstention"] = a.InsufficientEvidence ? 1 : 0;
            failure = a.InsufficientEvidence ? "reported insufficient evidence for an answerable question"
                : covered < required.Count ? $"answer context lacks {required.Count - covered}/{required.Count} required evidence"
                : null;
        }
        return new QueryOutcome { QueryId = q.Id, Suite = Suites.EndToEnd, Category = category, Type = q.Type, Measures = m, LatencyMs = ms, Failure = failure };
    }

    /// <summary>For judgments naming a section: share of that section's chunks present in the context.</summary>
    private double? SectionCompleteness(BenchmarkQuery q, AssembledContext ctx)
    {
        var withSection = q.Relevant.Where(j => j.Required && j.Section is not null).ToList();
        if (withSection.Count == 0) return null;
        var ratios = new List<double>();
        foreach (var j in withSection)
        {
            var src = index.Store.GetSourceByIdentity(j.SourceIdentity);
            if (src is null) continue;
            var parts = index.Store.ChunksForSource(src.Id).Where(c => c.Section is not null && c.Section.Contains(j.Section!, StringComparison.OrdinalIgnoreCase)).ToList();
            if (parts.Count == 0) continue;
            ratios.Add((double)parts.Count(p => ctx.Chunks.Any(c => c.SourceId == src.Id && c.Text.Contains(p.Text.Length > 200 ? p.Text[..200] : p.Text, StringComparison.Ordinal))) / parts.Count);
        }
        return ratios.Count == 0 ? null : ratios.Average();
    }

    public static JudgedRanking Judge(BenchmarkQuery q, IReadOnlyList<RetrievedChunk> ranked) =>
        new(ranked.Select(c => (IReadOnlyList<int>)q.Relevant.Select((j, i) => (j, i)).Where(x => x.j.IsSatisfiedBy(c)).Select(x => x.i).ToList()).ToList(),
            q.Relevant.Select(j => j.Grade).ToList());

    private static IReadOnlyList<RankedHit> Hits(BenchmarkQuery q, IReadOnlyList<RetrievedChunk> list, int k) =>
        list.Take(k).Select((c, i) => new RankedHit(i + 1, c.SourceUri, c.Section, c.Page, c.Sheet, Math.Round(c.Score, 4),
            q.Relevant.Select((j, idx) => (j, idx)).Where(x => x.j.IsSatisfiedBy(c)).Select(x => x.idx).ToArray())).ToList();

    private string CategoryOf(BenchmarkQuery q)
    {
        if (q.Category is not null) return q.Category;
        var src = q.Relevant.FirstOrDefault()?.SourceIdentity;
        if (src is null) return SourceCategories.Other;
        if (_categoryCache.TryGetValue(src, out var c)) return c;
        var row = index.Store.GetSourceByIdentity(src);
        var text = row is null ? null : index.Store.GetRawText(row.Id);
        return _categoryCache[src] = SourceCategories.Classify(src, row?.Kind ?? SourceKind.VaultNote, text);
    }

    public static string StrategyName(RetrievalStrategy s) => s switch
    {
        RetrievalStrategy.NoRetrieval => "no_retrieval",
        RetrievalStrategy.DirectLookup => "direct_lookup",
        RetrievalStrategy.Graph => "graph",
        RetrievalStrategy.Agentic => "agentic",
        _ => "hybrid"
    };
}
