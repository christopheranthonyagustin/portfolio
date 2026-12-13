using System.Text.RegularExpressions;

namespace Mindora.Core.Retrieval;

/// <summary>
/// Paraphrase vocabulary for lexical retrieval (remediation 2026-12-14, P3/P7A). Users describe Mindora's components in
/// everyday words that its documentation does not use: "the vector search service is down" for "Qdrant is unavailable",
/// "keyword search" for "FTS5/BM25". BM25 cannot connect the two, and on the real index the paraphrased question ranked
/// knowledge-quality notes above ADR 0009 (degraded mode). Like <see cref="PersonalVocabulary"/>, the list is small,
/// fixed and explicit; it only appends the documentation's terms to the lexical query and to the reranker's terms. It never
/// removes the user's words, and the dense (embedding) query is left as the user wrote it.
/// </summary>
public static partial class RetrievalVocabulary
{
    private static readonly (Regex Trigger, Regex? Context, string Terms)[] Rules =
    [
        // A vector service named by its role.
        (Trigger(@"\bvector (search|database|db|store|index|service|engine)\b|\bsemantic search (service|engine)\b"), null, "qdrant"),
        // An outage of a service: the degraded-mode vocabulary of ADR 0009.
        (Trigger(@"\b(is|are|goes|went|was) (down|offline)\b|\b(down|offline|unavailable|unreachable|outage|not running|stops? working|crash(es|ed)?|fails?|failing)\b"),
         Trigger(@"\b(qdrant|ollama|vector|embedding|search|service|server|database|index|model)\b"), "unavailable fallback degraded"),
        (Trigger(@"\bkeyword(s)? (search|retrieval|results|matching)\b|\bfull[- ]text search\b"), null, "lexical fts5 bm25"),
        (Trigger(@"\b(merge[sd]?|merging|combin(e|es|ed|ing)|fus(e|es|ed|ing)|blend(s|ed|ing)?)\b.*\b(results|lists|rankings|scores)\b|\b(results|lists|rankings) (are )?(merged|combined|fused)\b"), null, "fusion rrf"),
    ];

    /// <summary>The query with the documentation terms of every matching rule appended, or the query unchanged.</summary>
    public static string Expand(string query)
    {
        var extra = Rules.Where(r => r.Trigger.IsMatch(query) && (r.Context is null || r.Context.IsMatch(query))).Select(r => r.Terms).Distinct().ToList();
        return extra.Count == 0 ? query : query + " " + string.Join(' ', extra);
    }

    private static Regex Trigger(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
