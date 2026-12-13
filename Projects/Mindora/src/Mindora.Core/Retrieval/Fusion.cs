using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Core.Retrieval;

public static class Fusion
{
    public const string Rrf = "rrf";
    public const string Linear = "linear";
    public const string HeuristicReranker = "heuristic-v1";
    public const string NoReranker = "none";

    /// <summary>(Weighted) Reciprocal Rank Fusion of several ranked lists (keyed by chunk id): Σ w / (k + rank).</summary>
    public static List<RetrievedChunk> ReciprocalRank(IEnumerable<IReadOnlyList<RetrievedChunk>> lists, int k = 60, IReadOnlyList<double>? weights = null)
    {
        var scores = new Dictionary<long, (RetrievedChunk Chunk, double Score, List<string> Retrievers)>();
        var li = 0;
        foreach (var list in lists)
        {
            var w = weights is not null && li < weights.Count ? weights[li] : 1.0;
            li++;
            for (var rank = 0; rank < list.Count; rank++)
            {
                var c = list[rank];
                var add = w / (k + rank + 1);
                if (scores.TryGetValue(c.ChunkId, out var e))
                {
                    e.Retrievers.Add(c.Retriever);
                    e.Chunk.DenseScore ??= c.DenseScore;
                    e.Chunk.LexicalScore ??= c.LexicalScore;
                    e.Chunk.DenseRank ??= c.DenseRank;
                    e.Chunk.LexicalRank ??= c.LexicalRank;
                    scores[c.ChunkId] = (e.Chunk, e.Score + add, e.Retrievers);
                }
                else scores[c.ChunkId] = (c with { }, add, [c.Retriever]);
            }
        }
        return scores.Values.Select(v =>
        {
            v.Chunk.Score = v.Score;
            v.Chunk.FusedScore = v.Score;
            v.Chunk.Retriever = string.Join("+", v.Retrievers.Distinct());
            return v.Chunk;
        }).OrderByDescending(c => c.Score).ThenBy(c => c.ChunkId).ToList();
    }

    /// <summary>Weighted sum of min-max normalized dense similarity and BM25 scores (a chunk missing from a list scores 0 there).</summary>
    public static List<RetrievedChunk> LinearCombination(IReadOnlyList<RetrievedChunk> dense, IReadOnlyList<RetrievedChunk> lexical, double denseWeight, double lexicalWeight)
    {
        static Func<double, double> Norm(IEnumerable<double> values)
        {
            var v = values.ToList();
            if (v.Count == 0) return _ => 0;
            var (min, max) = (v.Min(), v.Max());
            return max - min < 1e-12 ? _ => 1 : x => (x - min) / (max - min);
        }
        var nd = Norm(dense.Select(d => d.DenseScore ?? d.Score));
        var nl = Norm(lexical.Select(l => l.LexicalScore ?? l.Score));
        var all = new Dictionary<long, RetrievedChunk>();
        foreach (var d in dense) all[d.ChunkId] = d with { Score = denseWeight * nd(d.DenseScore ?? d.Score) };
        foreach (var l in lexical)
        {
            var s = lexicalWeight * nl(l.LexicalScore ?? l.Score);
            if (all.TryGetValue(l.ChunkId, out var e))
            {
                e.Score += s;
                e.LexicalScore ??= l.LexicalScore;
                e.LexicalRank ??= l.LexicalRank;
                e.Retriever = e.Retriever + "+" + l.Retriever;
            }
            else all[l.ChunkId] = l with { Score = s };
        }
        return all.Values.Select(c => { c.FusedScore = c.Score; return c; }).OrderByDescending(c => c.Score).ThenBy(c => c.ChunkId).ToList();
    }

    /// <summary>
    /// Reranks the top <paramref name="depth"/> fused candidates (0 = all). "heuristic-v1" blends fused rank score with
    /// query-term coverage, dense similarity, title match and epistemic status; "none" keeps the fused order. Both
    /// produce a normalized relevance in [0,1] used for evidence grading.
    /// </summary>
    public static List<RetrievedChunk> Rerank(string query, IReadOnlyList<RetrievedChunk> fused, string reranker = HeuristicReranker, int depth = 0, TermRarity? rarity = null)
    {
        if (fused.Count == 0) return [];
        var maxFused = fused.Max(c => c.Score);
        foreach (var c in fused) c.FusedScore ??= c.Score;
        var head = depth > 0 ? fused.Take(depth).ToList() : fused.ToList();
        var tail = depth > 0 ? fused.Skip(depth).ToList() : [];
        if (reranker == NoReranker)
        {
            foreach (var c in fused) c.Score = Math.Round(maxFused > 0 ? c.Score / maxFused : 0, 4);
            return fused.OrderByDescending(c => c.Score).ToList();
        }
        if (reranker != HeuristicReranker) throw new ArgumentException($"Unknown reranker '{reranker}' (known: {HeuristicReranker}, {NoReranker}).");
        // Terms keep technical identifiers whole with their equivalent forms ("bge-m3" = "bge m3"), and short ones such as
        // "m3" or "v2" count (fix 3, 2026-12-13; before, tokens of 1-2 characters were ignored here).
        var qTerms = QueryNormalizer.Normalize(query).Terms;
        foreach (var c in head)
        {
            var text = Fingerprints.Normalize(c.Text + " " + c.Title + " " + c.Section);
            var title = Fingerprints.Normalize(c.Title);
            // Half plain, half rarity-weighted: a rare verb ("listen") should not outweigh the subject. With term rarity, a passage covering the question's specific terms outranks one that only repeats its common words.
            var coverage = qTerms.Count == 0 ? 0 : rarity is null ? (double)qTerms.Count(t => QueryNormalizer.Contains(text, t)) / qTerms.Count
                : 0.5 * qTerms.Count(t => QueryNormalizer.Contains(text, t)) / (double)qTerms.Count + 0.5 * rarity.Coverage(qTerms, t => QueryNormalizer.Contains(text, t));
            var titleHit = rarity is null ? (qTerms.Any(t => QueryNormalizer.Contains(title, t)) ? 1.0 : 0.0) : rarity.Coverage(qTerms, t => QueryNormalizer.Contains(title, t));
            var dense = c.DenseScore is { } d ? Math.Clamp(d, 0, 1) : 0;
            var statusWeight = c.Status switch
            {
                EvidenceStatus.Verified or EvidenceStatus.Corroborated => 1.0,
                EvidenceStatus.Incorrect or EvidenceStatus.Outdated => 0.3,
                EvidenceStatus.Disputed => 0.7,
                _ => 0.85
            };
            var fusedNorm = maxFused > 0 ? c.Score / maxFused : 0;
            c.Score = Math.Round((0.35 * fusedNorm + 0.35 * coverage + 0.15 * dense + 0.15 * titleHit) * statusWeight, 4);
        }
        // Candidates beyond the rerank depth stay below the reranked ones, in fused order.
        var floor = head.Count > 0 ? head.Min(c => c.Score) : 1;
        for (var i = 0; i < tail.Count; i++) tail[i].Score = Math.Round(Math.Max(0, floor - 0.0001 * (i + 1)), 4);
        return head.OrderByDescending(c => c.Score).Concat(tail).ToList();
    }

    public static List<string> QueryTerms(string query) =>
        Fingerprints.Tokens(query).Where(t => t.Length > 2 && !Stop.Contains(t)).Distinct().ToList();

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","and","for","are","was","were","with","what","which","who","how","why","when","where","does","did","my","you","your",
        "from","about","can","should","would","there","their","this","that","into","have","has","had","been","any","all","use","used","using"
    };
}