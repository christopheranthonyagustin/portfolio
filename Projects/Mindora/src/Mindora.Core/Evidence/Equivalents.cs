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
        // Remediation 2026-12-14 (P2/P7): users say "vector search service", "vector database" or "vector store" for the same
        // thing. "Qdrant" is deliberately not in this group: it is one product, and a claim naming another product must not match
        // a heading that only says "vector database" (harness R-NEG1). "Down" and "offline" are what the degraded-mode ADR calls
        // "unavailable" or "missing"; "find notes" is retrieval.
        ["vector database", "vector store", "vector index", "vector search service", "vector search", "vector service", "vector db"],
        ["unavailable", "down", "offline", "unreachable", "not running", "not available", "missing"],
        ["retrieval", "search", "retrieve", "retrieves", "retrieved", "find notes", "finds notes", "find documents"],
        ["health status", "health check", "health"],
        ["chat model", "local chat model", "local llm", "llm", "chatmodel", "local_llm"],
        ["embedding model", "embeddingmodel", "embeddings model"],
        ["mdt", "mdts", "mobile data terminal", "mobile data terminals"],
        ["fms", "fleet management system"],
    ];

    private static readonly (string Product, string[] Category)[] Implies =
    [
        ("qdrant", ["vector database", "vector store", "vector search service", "vector search", "vector service"]),
    ];

    /// <summary>The normalized text with every member of each group it mentions appended.</summary>
    public static string Expand(string normalized)
    {
        var padded = " " + normalized.Replace('_', ' ') + " ";
        var extra = new List<string>();
        foreach (var g in Groups)
            if (g.Any(m => Has(padded, m.Replace('_', ' '))))
                extra.AddRange(g.Where(m => !Has(padded, m.Replace('_', ' '))));
        // One-way: a product implies its category, never the reverse ("Qdrant" is a vector database; a heading that says
        // "vector database" does not name Qdrant). Remediation 2026-12-14, P7A and harness R-NEG1.
        foreach (var (product, category) in Implies)
            if (Has(padded, product)) extra.AddRange(category.Where(m => !Has(padded, m)));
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
