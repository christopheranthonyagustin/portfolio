using System.Globalization;
using System.Text;
using System.Text.Json;
using Mindora.Core.Evaluation;

namespace Mindora.App.Evaluation;

public sealed record Regression(string Suite, string Group, string Metric, double Baseline, double Current)
{
    public double Delta => Current - Baseline;
}

public sealed record AffectedCase(string Suite, string QueryId, string Change);

public sealed record Comparison(string BaselineRun, string CurrentRun, bool Comparable, string? Reason, IReadOnlyList<Regression> Regressions,
    IReadOnlyList<Regression> Improvements, IReadOnlyList<AffectedCase> Affected)
{
    public bool HasRegressions => Regressions.Count > 0;
}

/// <summary>Proposed acceptance targets (from the requirement). They are not accepted until you review them.</summary>
public static class Targets
{
    public const string Status = "proposed (not yet accepted; review in docs/personal/retrieval-quality.md)";
    public static readonly (string Metric, double Min)[] HybridRerank = [("Recall@5", 0.90), ("Precision@5", 0.80), ("MRR@10", 0.85), ("NDCG@10", 0.85)];
}

public static class EvalReporting
{
    private static readonly HashSet<string> LowerIsBetter = ["redundant_chunks", "truncation_losses", "retrieval_misses", "false_abstention", "graded_evidence", "top_score"];

    public static List<SuiteSummary> Summarize(BenchmarkResult r)
    {
        var result = new List<SuiteSummary>();
        foreach (var suite in r.Outcomes.Select(o => o.Suite).Distinct())
        {
            var outs = r.Outcomes.Where(o => o.Suite == suite).ToList();
            var groups = new List<(string, List<QueryOutcome>)> { ("all", outs) };
            groups.AddRange(outs.GroupBy(o => o.Category).OrderBy(g => g.Key).Select(g => ("category:" + g.Key, g.ToList())));
            groups.AddRange(outs.GroupBy(o => o.Type).OrderBy(g => g.Key).Select(g => ("type:" + g.Key, g.ToList())));
            foreach (var (name, list) in groups)
            {
                var mean = new Dictionary<string, double>();
                var ci = new Dictionary<string, double>();
                var withMetrics = list.Where(o => o.Metrics is not null).Select(o => o.Metrics!).ToList();
                if (withMetrics.Count > 0)
                {
                    var ms = MetricSummary.Of(name, withMetrics);
                    foreach (var (k, v) in ms.Mean) mean[k] = v;
                    foreach (var (k, v) in ms.Ci95) ci[k] = v;
                }
                foreach (var key in list.SelectMany(o => o.Measures.Keys).Distinct())
                {
                    var vals = list.Where(o => o.Measures.ContainsKey(key)).Select(o => o.Measures[key]).ToList();
                    mean[key] = vals.Average();
                }
                mean["pass_rate"] = (double)list.Count(o => o.Failure is null) / list.Count;
                var lat = list.Where(o => o.LatencyMs > 0).Select(o => o.LatencyMs).ToList();
                if (lat.Count > 0)
                {
                    var d = Distribution.Of(lat);
                    mean["latency_ms_mean"] = d.Mean;
                    mean["latency_ms_p95"] = d.P95;
                }
                result.Add(new SuiteSummary(suite, name, list.Count, mean, ci));
            }
        }
        return result;
    }

    public static Comparison Compare(EvalHistory h, string baselineId, string currentId, double tolerance = 0.02)
    {
        var b = h.Run(baselineId) ?? throw new ArgumentException($"No run '{baselineId}'.");
        var c = h.Run(currentId) ?? throw new ArgumentException($"No run '{currentId}'.");
        if (b.DatasetId != c.DatasetId || b.DatasetVersion != c.DatasetVersion)
            return new(b.Id, c.Id, false, $"different benchmark ({b.DatasetId} v{b.DatasetVersion} vs {c.DatasetId} v{c.DatasetVersion}): results are not comparable", [], [], []);
        if (b.DatasetHash != c.DatasetHash)
            return new(b.Id, c.Id, false, "same benchmark version but different content: the dataset was edited without a version bump", [], [], []);

        var bs = h.Summaries(b.Id).ToDictionary(s => (s.Suite, s.Group));
        var regressions = new List<Regression>();
        var improvements = new List<Regression>();
        foreach (var s in h.Summaries(c.Id).Where(s => s.Group == "all" || s.Group.StartsWith("category:")))
        {
            if (!bs.TryGetValue((s.Suite, s.Group), out var old)) continue;
            foreach (var (metric, value) in s.Mean)
            {
                if (!old.Mean.TryGetValue(metric, out var before)) continue;
                if (metric.StartsWith("latency"))
                {
                    if (before > 0 && value > before * 1.5 && value - before > 20) regressions.Add(new(s.Suite, s.Group, metric, before, value));
                    continue;
                }
                if (metric is "estimated_tokens" or "budget_use" or "chunks" or "sub_queries" or "llm_calls" or "retrieval_calls" or "abstained" or "rewrite_delta" or "decompose_delta" or "rerank_ms" or "embed_ms" or "vector_search_ms") continue;
                var worse = LowerIsBetter.Contains(metric) ? value - before : before - value;
                var threshold = LowerIsBetter.Contains(metric) && metric != "top_score" ? 0.5 : tolerance;
                if (worse > threshold) regressions.Add(new(s.Suite, s.Group, metric, before, value));
                else if (-worse > threshold) improvements.Add(new(s.Suite, s.Group, metric, before, value));
            }
        }
        var bo = h.Outcomes(b.Id).ToDictionary(o => (o.Suite, o.QueryId));
        var affected = new List<AffectedCase>();
        foreach (var o in h.Outcomes(c.Id))
        {
            if (!bo.TryGetValue((o.Suite, o.QueryId), out var old)) { affected.Add(new(o.Suite, o.QueryId, "new query (no baseline)")); continue; }
            if (o.Metrics is not null && old.Metrics is not null)
            {
                var dr = o.Metrics["Recall@10"] - old.Metrics["Recall@10"];
                var dm = o.Metrics["MRR@10"] - old.Metrics["MRR@10"];
                if (dr < -1e-9 || dm < -0.1) affected.Add(new(o.Suite, o.QueryId, $"Recall@10 {old.Metrics["Recall@10"]:P0} → {o.Metrics["Recall@10"]:P0}, MRR@10 {old.Metrics["MRR@10"]:0.00} → {o.Metrics["MRR@10"]:0.00}"));
            }
            else if (o.Failure is not null && old.Failure is null) affected.Add(new(o.Suite, o.QueryId, "now fails: " + o.Failure));
        }
        return new(b.Id, c.Id, true, null, regressions, improvements, affected);
    }

    public static string Markdown(EvalHistory h, string runId, BenchmarkDataset d, Comparison? cmp, IReadOnlyList<PairEvaluation>? pairs, IReadOnlyList<ChunkQualitySummary>? chunking)
    {
        var run = h.Run(runId)!;
        var sums = h.Summaries(runId);
        var outs = h.Outcomes(runId);
        var cfg = JsonSerializer.Deserialize<ExperimentConfig>(h.RunField(runId, "experiment_json"), BenchmarkDataset.Json)!;
        var stats = JsonDocument.Parse(h.RunField(runId, "index_stats_json")).RootElement;
        var resources = JsonSerializer.Deserialize<Dictionary<string, string>>(h.RunField(runId, "resources_json"))!;
        var issues = JsonSerializer.Deserialize<List<DatasetIssue>>(h.RunField(runId, "issues_json"))!;
        var sb = new StringBuilder();
        string P(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

        sb.AppendLine($"# Retrieval benchmark run {run.Id}");
        sb.AppendLine();
        sb.AppendLine($"- **Date:** {run.StartedAt}{(run.Label.Length > 0 ? $" · label: {run.Label}" : "")}");
        sb.AppendLine($"- **Benchmark:** {d.Id} v{d.Version} (content hash {d.ContentHash}), corpus: {d.Corpus}, {d.Queries.Count} queries ({d.Queries.Count(q => q.Type == QueryTypes.Negative)} without an answer), {d.SimilarityPairs.Count} similarity pairs");
        sb.AppendLine($"- **Review status:** dataset {d.Review.Status}{(d.Review.Reviewer is null ? "" : $" by {d.Review.Reviewer}")}; {d.ReviewedQueries}/{d.Queries.Count} queries marked reviewed");
        sb.AppendLine($"- **Experiment:** {cfg.Name} · chunking {cfg.Chunking.ToConfig()} · embedding {run.Embedder} · vectors {run.VectorBackend}");
        var r = cfg.Retrieval;
        sb.AppendLine($"- **Retrieval:** top_k {r.TopK}, candidate pool {r.CandidatePool}, fusion {r.FusionMethod} (k {r.RrfK}, dense ×{r.DenseWeight}, lexical ×{r.LexicalWeight}), BM25 columns {r.LexicalColumnWeights}, reranker {r.Reranker} (depth {(r.RerankDepth == 0 ? "all" : r.RerankDepth)}), evidence ≥ {r.MinEvidenceScore}");
        sb.AppendLine($"- **Context:** budget {r.ContextCharBudget} chars (~{Mindora.Core.Retrieval.Tokens.Estimate(r.ContextCharBudget)} tokens), dedup {(r.ContextDedupThreshold > 0 ? r.ContextDedupThreshold.ToString(CultureInfo.InvariantCulture) : "off")}, parent expansion {(r.ContextParentExpansion ? "on" : "off")}; generator {run.Generator}");
        sb.AppendLine($"- **Index:** {stats.GetProperty("Sources").GetInt32()} sources, {stats.GetProperty("Chunks").GetInt32()} chunks ({stats.GetProperty("Scan").GetString()})");
        sb.AppendLine($"- **Resources:** {string.Join(", ", resources.Select(kv => $"{kv.Key} {kv.Value}"))}");
        sb.AppendLine();

        if (issues.Count > 0)
        {
            sb.AppendLine("## Dataset issues found in this run");
            sb.AppendLine();
            sb.AppendLine("These judgments cannot be satisfied by anything in the index. They count as misses; they were not removed.");
            sb.AppendLine();
            foreach (var i in issues) sb.AppendLine($"- `{i.QueryId}`: {i.Issue}");
            sb.AppendLine();
        }

        var ranking = Suites.Ranking.Where(s => sums.Any(x => x.Suite == s)).ToList();
        if (ranking.Count > 0)
        {
            sb.AppendLine("## Retrieval suites (queries with an answer)");
            sb.AppendLine();
            sb.AppendLine("| Suite | n | Recall@5 | Recall@10 | Precision@5 | Precision@10 | HitRate@5 | MRR@10 | NDCG@10 | MAP | Latency mean / p95 (ms) |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var s in ranking.Select(s => sums.First(x => x.Suite == s && x.Group == "all")))
                sb.AppendLine($"| {s.Suite} | {s.Queries} | {string.Join(" | ", QueryMetrics.Names.Select(m => $"{P(s.Mean[m])} ±{P(s.Ci95[m])}"))} | {s.Mean.GetValueOrDefault("latency_ms_mean"):0.0} / {s.Mean.GetValueOrDefault("latency_ms_p95"):0.0} |");
            sb.AppendLine();
            sb.AppendLine("± is the 95% interval half-width of the mean (normal approximation; indicative only below ~30 queries).");
            sb.AppendLine();
            sb.AppendLine("### By source category (Recall@10 / MRR@10 / NDCG@10, n)");
            sb.AppendLine();
            sb.AppendLine("| Category | " + string.Join(" | ", ranking) + " |");
            sb.AppendLine("|---|" + string.Concat(ranking.Select(_ => "---|")));
            foreach (var cat in sums.Where(s => s.Group.StartsWith("category:")).Select(s => s.Group).Distinct().Order())
                sb.AppendLine($"| {cat[9..]} | " + string.Join(" | ", ranking.Select(su => sums.FirstOrDefault(x => x.Suite == su && x.Group == cat && x.Mean.ContainsKey("Recall@10")) is { } x
                    ? $"{P(x.Mean["Recall@10"])} / {P(x.Mean["MRR@10"])} / {P(x.Mean["NDCG@10"])} (n={x.Queries})" : "–")) + " |");
            var missing = SourceCategories.All.Where(c => c != SourceCategories.Other && !sums.Any(s => s.Group == "category:" + c)).ToList();
            if (missing.Count > 0) { sb.AppendLine(); sb.AppendLine($"No queries in this benchmark for: {string.Join(", ", missing)}."); }
            sb.AppendLine();
            sb.AppendLine("### By query type (hybrid-rerank: Recall@10 / MRR@10, n)");
            sb.AppendLine();
            foreach (var t in sums.Where(s => s.Suite == Suites.HybridRerank && s.Group.StartsWith("type:") && s.Mean.ContainsKey("Recall@10")))
                sb.AppendLine($"- {t.Group[5..]}: {P(t.Mean["Recall@10"])} / {P(t.Mean["MRR@10"])} (n={t.Queries})");
            sb.AppendLine();
        }

        var neg = outs.Where(o => o.Suite == Suites.NoAnswer).ToList();
        if (neg.Count > 0)
            sb.AppendLine($"Questions without an answer in the corpus: {neg.Count(o => o.Failure is null)}/{neg.Count} produced no chunk above the evidence threshold (mean top score {neg.Average(o => o.Measures.GetValueOrDefault("top_score")):0.000}).\n");

        void Measures(string suite, string title, params string[] keys)
        {
            var s = sums.FirstOrDefault(x => x.Suite == suite && x.Group == "all");
            if (s is null) return;
            sb.AppendLine($"## {title}");
            sb.AppendLine();
            sb.AppendLine($"n = {s.Queries}; pass rate {s.Mean["pass_rate"]:P0}");
            sb.AppendLine();
            foreach (var k in keys.Where(s.Mean.ContainsKey)) sb.AppendLine($"- {k}: {P(s.Mean[k])}");
            if (s.Mean.ContainsKey("latency_ms_mean")) sb.AppendLine($"- latency: mean {s.Mean["latency_ms_mean"]:0} ms, p95 {s.Mean["latency_ms_p95"]:0} ms");
            sb.AppendLine();
        }
        Measures(Suites.Routing, "Query routing", "correct");
        Measures(Suites.Rewriting, "Query rewriting and decomposition (Recall@10 of hybrid-rerank)", "recall10_original", "recall10_rewritten", "recall10_decomposed", "rewrite_delta", "decompose_delta");
        Measures(Suites.Context, "Context assembly and evidence coverage", "evidence_coverage", "context_relevance", "provenance_complete", "conflicts_preserved", "parent_section_included", "redundant_chunks", "truncation_losses", "retrieval_misses", "budget_use", "estimated_tokens", "chunks");
        Measures(Suites.EndToEnd, "End-to-end grounded retrieval", "evidence_coverage", "citation_precision", "grounded", "false_abstention", "correct_abstention", "llm_calls");

        var hr = sums.FirstOrDefault(x => x.Suite == Suites.HybridRerank && x.Group == "all");
        if (hr is not null && hr.Mean.ContainsKey("Recall@5"))
        {
            sb.AppendLine($"## Acceptance targets ({Targets.Status})");
            sb.AppendLine();
            sb.AppendLine("| Metric (hybrid-rerank) | Target | Actual | Result |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var (m, min) in Targets.HybridRerank)
                sb.AppendLine($"| {m} | ≥ {min:0.00} | {P(hr.Mean[m])} | {(hr.Mean[m] >= min ? "meets" : "**below**")} |");
            sb.AppendLine();
            if (Targets.HybridRerank.Any(t => t.Metric == "Precision@5"))
                sb.AppendLine("Precision@5 counts every top-5 chunk that satisfies a judgment. A query with one short relevant section can reach at most 0.2–0.4, so this target only makes sense for queries with several relevant chunks; see the limitations.\n");
        }

        if (pairs is { Count: > 0 })
        {
            sb.AppendLine("## Embedding similarity pairs");
            sb.AppendLine();
            sb.AppendLine("| Model | Group | +pairs | −pairs | mean + | mean − | margin | AUC | best threshold | accuracy |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var p in pairs) sb.AppendLine($"| {p.Model} | {p.Group} | {p.Positives} | {p.Negatives} | {P(p.MeanPositive)} | {P(p.MeanNegative)} | {P(p.Margin)} | {P(p.Auc)} | {P(p.BestThreshold)} | {p.BestAccuracy:P0} |");
            sb.AppendLine();
            foreach (var p in pairs.Where(p => p.Group == "all"))
                foreach (var w in p.Misordered.Take(8)) sb.AppendLine($"- {p.Model}: {w.Pair.Label} {w.Pair.Kind} pair scored {w.Cosine:0.000}: \"{w.Pair.A}\" / \"{w.Pair.B}\"");
            sb.AppendLine();
        }

        if (chunking is { Count: > 0 }) sb.Append(ChunkingMarkdown(chunking));

        if (cmp is not null)
        {
            sb.AppendLine($"## Comparison with baseline {cmp.BaselineRun}");
            sb.AppendLine();
            if (!cmp.Comparable) sb.AppendLine("Not comparable: " + cmp.Reason);
            else
            {
                sb.AppendLine(cmp.HasRegressions ? $"**{cmp.Regressions.Count} regression(s)** (tolerance 0.02 absolute for scores):" : "No regressions.");
                foreach (var g in cmp.Regressions) sb.AppendLine($"- {g.Suite} [{g.Group}] {g.Metric}: {g.Baseline:0.000} → {g.Current:0.000} ({g.Delta:+0.000;-0.000})");
                if (cmp.Improvements.Count > 0) { sb.AppendLine(); sb.AppendLine("Improvements:"); foreach (var g in cmp.Improvements) sb.AppendLine($"- {g.Suite} [{g.Group}] {g.Metric}: {g.Baseline:0.000} → {g.Current:0.000}"); }
                if (cmp.Affected.Count > 0) { sb.AppendLine(); sb.AppendLine("Affected test cases:"); foreach (var a in cmp.Affected.Take(60)) sb.AppendLine($"- {a.Suite} `{a.QueryId}`: {a.Change}"); }
            }
            sb.AppendLine();
        }
        else sb.AppendLine("## Comparison\n\nNo accepted baseline for this benchmark version and experiment yet (`mindora eval accept <run> --reason \"…\"`).\n");

        var failures = outs.Where(o => o.Failure is not null).GroupBy(o => o.Suite).ToList();
        if (failures.Count > 0)
        {
            sb.AppendLine("## Failures (actionable)");
            sb.AppendLine();
            var queries = d.Queries.ToDictionary(q => q.Id);
            foreach (var g in failures)
            {
                sb.AppendLine($"### {g.Key} ({g.Count()} of {outs.Count(o => o.Suite == g.Key)})");
                sb.AppendLine();
                foreach (var o in g.OrderBy(o => o.QueryId))
                {
                    var q = queries.GetValueOrDefault(o.QueryId);
                    sb.AppendLine($"- `{o.QueryId}` ({o.Category}, {o.Type}) \"{q?.Query}\": {o.Failure}");
                }
                sb.AppendLine();
            }
            sb.AppendLine("Diagnose a single query with `mindora explain \"<query>\"` (production index) — it lists every candidate with its lexical, dense, fused and reranked score.");
            sb.AppendLine();
        }

        sb.AppendLine("## Limitations of this run");
        sb.AppendLine();
        var answerable = d.Queries.Count(q => q.Type != QueryTypes.Negative);
        if (answerable < 30) sb.AppendLine($"- Small sample: {answerable} answerable queries. Differences below the ± intervals are not meaningful.");
        if (d.ReviewedQueries < d.Queries.Count) sb.AppendLine($"- {d.Queries.Count - d.ReviewedQueries} queries and their judgments are drafts pending your review; treat the scores as provisional.");
        if (run.Embedder.StartsWith("hash-baseline")) sb.AppendLine("- Dense results come from the hash baseline (no semantic model): they say nothing about BGE-M3.");
        if (run.VectorBackend.StartsWith("exact")) sb.AppendLine("- Dense search was exact (in memory); production Qdrant uses HNSW, which can differ slightly at large scale.");
        if (run.Generator == "extractive") sb.AppendLine("- End-to-end used the extractive generator (no LLM): it measures evidence and citations, not LLM answer quality.");
        sb.AppendLine("- Judgments are evidence-level (source + section + phrase): a relevant chunk the judgments do not describe counts as not relevant, which lowers precision.");
        return sb.ToString();
    }

    public static string ChunkingMarkdown(IReadOnlyList<ChunkQualitySummary> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Chunk quality by strategy");
        sb.AppendLine();
        sb.AppendLine("| Config | Group | Sources | Chunks | Complete | Redundant | Clean boundaries | Split code | Headless tables | Cohesion | Boundary contrast | Heading kept | Page/sheet kept | Overlap rate | Size chars p50 / p90 / max | Tokens mean | <min | >max |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);
        string N(double? v) => v is null ? "–" : F(v.Value);
        foreach (var r in rows)
            sb.AppendLine($"| {r.Config} | {r.Group} | {r.Sources} | {r.Chunks} | {F(r.Completeness)} | {F(r.Redundancy)} | {F(r.BoundaryIntegrity)} | {r.SplitCodeBlocks} | {r.HeaderlessTableFragments} | {F(r.Cohesion)} | {F(r.BoundaryContrast)} | {N(r.HeadingContext)} | {N(r.LocationProvenance)} | {F(r.OverlapRate)} | {r.SizeChars.P50:0} / {r.SizeChars.P90:0} / {r.SizeChars.Max:0} | {r.SizeTokens.Mean:0} | {r.BelowMinShare:P0} | {r.AboveMaxShare:P0} |");
        sb.AppendLine();
        sb.AppendLine("Cohesion and boundary contrast are lexical proxies (word overlap of adjacent sentences), not embedding-based semantic coherence. Tokens are estimated as characters / 4.");
        sb.AppendLine();
        return sb.ToString();
    }
}
