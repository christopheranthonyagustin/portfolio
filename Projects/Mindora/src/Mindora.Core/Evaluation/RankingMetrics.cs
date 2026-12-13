namespace Mindora.Core.Evaluation;

/// <summary>
/// One query's ranked results judged against its relevance judgments. <see cref="Matches"/>[r] holds the indexes of the
/// judgments the chunk at rank r+1 satisfies (empty = not relevant). <see cref="Grades"/>[j] is judgment j's grade (1-3).
/// </summary>
public sealed record JudgedRanking(IReadOnlyList<IReadOnlyList<int>> Matches, IReadOnlyList<int> Grades);

/// <summary>Standard ranking metrics for one query (all in [0,1]).</summary>
public sealed record QueryMetrics(double Recall5, double Recall10, double Precision5, double Precision10, double HitRate5, double Mrr10, double Ndcg10, double AveragePrecision)
{
    public static readonly string[] Names = ["Recall@5", "Recall@10", "Precision@5", "Precision@10", "HitRate@5", "MRR@10", "NDCG@10", "MAP"];
    public double[] Values => [Recall5, Recall10, Precision5, Precision10, HitRate5, Mrr10, Ndcg10, AveragePrecision];
    public double this[string name] => Values[Array.IndexOf(Names, name)];
}

/// <summary>
/// Metric definitions (documented in docs/personal/retrieval-quality.md):
/// <list type="bullet">
/// <item>Relevance units are the judgments (expected evidence), not chunk ids, so different chunkings stay comparable.</item>
/// <item>Recall@k: share of judgments satisfied by at least one chunk in the top k.</item>
/// <item>Precision@k: share of the top k chunks that satisfy any judgment (denominator k; fewer results count as misses).</item>
/// <item>HitRate@k: 1 if any of the top k chunks is relevant.</item>
/// <item>MRR@10: 1 / rank of the first relevant chunk within the top 10.</item>
/// <item>NDCG@10: graded gain (2^grade - 1) credited once per judgment, at the first chunk that satisfies it; ideal = judgments sorted by grade.</item>
/// <item>MAP (per query, AP): mean over judgments of precision at the rank where each judgment is first satisfied (0 if never, cut at 100).</item>
/// </list>
/// </summary>
public static class RankingMetrics
{
    public static QueryMetrics Compute(JudgedRanking r) => new(
        RecallAt(r, 5), RecallAt(r, 10), PrecisionAt(r, 5), PrecisionAt(r, 10), HitRateAt(r, 5), MrrAt(r, 10), NdcgAt(r, 10), AveragePrecision(r, 100));

    public static double RecallAt(JudgedRanking r, int k)
    {
        if (r.Grades.Count == 0) return 0;
        var satisfied = r.Matches.Take(k).SelectMany(m => m).Distinct().Count();
        return (double)satisfied / r.Grades.Count;
    }

    public static double PrecisionAt(JudgedRanking r, int k) => k <= 0 ? 0 : (double)r.Matches.Take(k).Count(m => m.Count > 0) / k;

    public static double HitRateAt(JudgedRanking r, int k) => r.Matches.Take(k).Any(m => m.Count > 0) ? 1 : 0;

    public static double MrrAt(JudgedRanking r, int k)
    {
        for (var i = 0; i < Math.Min(k, r.Matches.Count); i++)
            if (r.Matches[i].Count > 0) return 1.0 / (i + 1);
        return 0;
    }

    public static double NdcgAt(JudgedRanking r, int k)
    {
        if (r.Grades.Count == 0) return 0;
        var credited = new HashSet<int>();
        double dcg = 0;
        for (var i = 0; i < Math.Min(k, r.Matches.Count); i++)
        {
            var fresh = r.Matches[i].Where(credited.Add).ToList();
            if (fresh.Count == 0) continue;
            var gain = fresh.Max(j => Gain(r.Grades[j]));
            dcg += gain / Math.Log2(i + 2);
        }
        var ideal = r.Grades.OrderByDescending(g => g).Take(k).Select((g, i) => Gain(g) / Math.Log2(i + 2)).Sum();
        return ideal > 0 ? dcg / ideal : 0;
    }

    public static double AveragePrecision(JudgedRanking r, int k = 100)
    {
        if (r.Grades.Count == 0) return 0;
        var seen = new HashSet<int>();
        double sum = 0;
        for (var i = 0; i < Math.Min(k, r.Matches.Count); i++)
        {
            var fresh = r.Matches[i].Count(seen.Add);
            if (fresh == 0) continue;
            sum += fresh * ((double)seen.Count / (i + 1));
        }
        return sum / r.Grades.Count;
    }

    private static double Gain(int grade) => Math.Pow(2, Math.Clamp(grade, 0, 3)) - 1;
}

/// <summary>Distribution summary of a sample (latency, sizes, scores).</summary>
public sealed record Distribution(int Count, double Mean, double Min, double P50, double P90, double P95, double Max)
{
    public static Distribution Of(IEnumerable<double> values)
    {
        var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
        if (v.Length == 0) return new(0, 0, 0, 0, 0, 0, 0);
        return new(v.Length, v.Average(), v[0], Pct(v, 0.5), Pct(v, 0.9), Pct(v, 0.95), v[^1]);
    }

    private static double Pct(double[] sorted, double p)
    {
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    public override string ToString() => Count == 0 ? "n/a" : $"mean {Mean:0.#} · p50 {P50:0.#} · p95 {P95:0.#} · max {Max:0.#}";
}

/// <summary>Mean of each metric over a group of queries, with the sample size and a 95% interval half-width for the mean.</summary>
public sealed record MetricSummary(string Group, int Queries, IReadOnlyDictionary<string, double> Mean, IReadOnlyDictionary<string, double> Ci95)
{
    public static MetricSummary Of(string group, IReadOnlyList<QueryMetrics> metrics)
    {
        var mean = new Dictionary<string, double>();
        var ci = new Dictionary<string, double>();
        foreach (var name in QueryMetrics.Names)
        {
            var v = metrics.Select(m => m[name]).ToList();
            var avg = v.Count == 0 ? 0 : v.Average();
            mean[name] = avg;
            // Normal approximation; with fewer than ~30 queries treat it as indicative only.
            ci[name] = v.Count < 2 ? 0 : 1.96 * Math.Sqrt(v.Sum(x => (x - avg) * (x - avg)) / (v.Count - 1)) / Math.Sqrt(v.Count);
        }
        return new(group, metrics.Count, mean, ci);
    }
}
