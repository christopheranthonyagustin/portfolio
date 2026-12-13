using Mindora.Core.Text;

namespace Mindora.Core.Evaluation;

/// <summary>Numerical integrity of a set of stored embedding vectors.</summary>
public sealed record VectorIntegrity(int Vectors, IReadOnlyDictionary<int, int> Dimensions, int NonFinite, int Zero, Distribution Norms, int DuplicateVectors)
{
    public bool Consistent => Dimensions.Count <= 1 && NonFinite == 0 && Zero == 0;

    public static VectorIntegrity Check(IEnumerable<float[]> vectors)
    {
        var dims = new Dictionary<int, int>();
        var norms = new List<double>();
        int n = 0, bad = 0, zero = 0;
        var seen = new HashSet<string>();
        var dup = 0;
        foreach (var v in vectors)
        {
            n++;
            dims[v.Length] = dims.GetValueOrDefault(v.Length) + 1;
            if (v.Any(x => !float.IsFinite(x))) { bad++; continue; }
            var norm = Math.Sqrt(v.Sum(x => (double)x * x));
            if (norm < 1e-9) zero++;
            norms.Add(norm);
            // Identical vectors for different texts point to truncation or a broken embedding call.
            var key = string.Join(",", v.Take(16).Select(x => x.ToString("R")));
            if (!seen.Add(key)) dup++;
        }
        return new(n, dims, bad, zero, Distribution.Of(norms), dup);
    }
}

public sealed record PairScore(SimilarityPair Pair, double Cosine);

/// <summary>How well an embedding model separates reviewed similar pairs from dissimilar ones.</summary>
public sealed record PairEvaluation(string Model, string Group, int Positives, int Negatives, double MeanPositive, double MeanNegative, double Margin,
    double Auc, double BestThreshold, double BestAccuracy, IReadOnlyList<PairScore> Misordered)
{
    public static PairEvaluation Of(string model, string group, IReadOnlyList<PairScore> scores)
    {
        var pos = scores.Where(s => s.Pair.Label == "positive").ToList();
        var neg = scores.Where(s => s.Pair.Label == "negative").ToList();
        double mp = pos.Count == 0 ? 0 : pos.Average(p => p.Cosine), mn = neg.Count == 0 ? 0 : neg.Average(p => p.Cosine);
        // AUC: probability that a random positive pair scores above a random negative pair.
        double auc = 0;
        if (pos.Count > 0 && neg.Count > 0)
        {
            double wins = 0;
            foreach (var p in pos) foreach (var q in neg) wins += p.Cosine > q.Cosine ? 1 : p.Cosine == q.Cosine ? 0.5 : 0;
            auc = wins / (pos.Count * neg.Count);
        }
        var (bt, ba) = (0.0, 0.0);
        foreach (var t in scores.Select(s => s.Cosine).Distinct().OrderBy(x => x))
        {
            var acc = (double)(pos.Count(p => p.Cosine >= t) + neg.Count(q => q.Cosine < t)) / Math.Max(1, scores.Count);
            if (acc > ba) (bt, ba) = (t, acc);
        }
        // Positives scoring below the best threshold and negatives above it: the pairs to look at.
        var wrong = scores.Where(s => s.Pair.Label == "positive" ? s.Cosine < bt : s.Cosine >= bt).OrderBy(s => s.Cosine).ToList();
        return new(model, group, pos.Count, neg.Count, mp, mn, mp - mn, auc, bt, ba, wrong);
    }

    public static double Cosine(float[] a, float[] b) => Fingerprints.Cosine(a, b);
}
