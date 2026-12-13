namespace Mindora.Core.Evidence;

/// <summary>
/// Equivalent terminology for claim checking (release 1.6.1). A claim is not unsupported because its source uses an
/// equivalent term: "Reciprocal Rank Fusion" and "RRF", "keyword" and "BM25", "semantic" and "dense". The groups are
/// closed and explicit (no learned similarity): each one names the same thing in Mindora's own documentation. The
/// expansion only adds words to a passage's normalized text; it never removes or changes what the passage states.
/// </summary>
public static class Equivalents
{
    private static readonly string[][] Groups =
    [
        ["rrf", "reciprocal rank fusion", "rank fusion"],
        ["bm25", "fts5", "fts", "full text", "full-text", "lexical", "keyword", "keywords"],
        ["dense", "semantic", "vector", "vectors", "embedding", "embeddings"],
        ["keyword-only", "keyword only", "keywords only", "lexical only", "lexical_only", "lexical_only_fallback"],
        ["fallback", "fall back", "falls back", "fell back"],
        ["vector database", "vector store", "vector index"],
        ["mdt", "mdts", "mobile data terminal", "mobile data terminals"],
        ["fms", "fleet management system"],
    ];

    /// <summary>The normalized text with every member of each group it mentions appended.</summary>
    public static string Expand(string normalized)
    {
        var padded = " " + normalized.Replace('_', ' ') + " ";
        var extra = new List<string>();
        foreach (var g in Groups)
            if (g.Any(m => Has(padded, m.Replace('_', ' '))))
                extra.AddRange(g.Where(m => !Has(padded, m.Replace('_', ' '))));
        return extra.Count == 0 ? normalized : normalized + " " + string.Join(" ", extra);
    }

    private static bool Has(string padded, string term)
    {
        var i = padded.IndexOf(term, StringComparison.Ordinal);
        while (i >= 0)
        {
            var before = i == 0 ? ' ' : padded[i - 1];
            var after = i + term.Length < padded.Length ? padded[i + term.Length] : ' ';
            if (!char.IsLetterOrDigit(before) && !char.IsLetterOrDigit(after)) return true;
            i = padded.IndexOf(term, i + 1, StringComparison.Ordinal);
        }
        return false;
    }
}
