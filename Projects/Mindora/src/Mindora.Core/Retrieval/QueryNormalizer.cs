using System.Text.RegularExpressions;

namespace Mindora.Core.Retrieval;

/// <summary>
/// A technical identifier found in a query ("BGE-M3", "bge m3", ".NET 10", "Qdrant 1.20.3", "GPT-6", "FTS5", "M3").
/// <see cref="Variants"/> are the written forms that mean the same identifier (hyphen, space, joined), all lower case.
/// </summary>
public sealed record QueryIdentifier(string Original, string Canonical, IReadOnlyList<string> Variants, IReadOnlyList<string> Parts);

/// <summary>A query term for ranking: a word, or an identifier with its equivalent forms.</summary>
public sealed record QueryTerm(string Text, IReadOnlyList<string> Variants, bool IsIdentifier);

/// <summary>The original query (kept for diagnostics and provenance) and what retrieval uses.</summary>
public sealed record NormalizedQuery(string Original, string Normalized, IReadOnlyList<QueryTerm> Terms, IReadOnlyList<QueryIdentifier> Identifiers)
{
    /// <summary>Content terms (words and identifiers) after stop words: 1–2 means a short keyword query.</summary>
    public int ContentTermCount => Terms.Count;
    public bool IsShort => Terms.Count is > 0 and <= 2;
}

/// <summary>
/// Query normalization that keeps technical identifiers intact (fix 3 of the 2026-12-13 retrieval audit). Nothing is
/// rewritten destructively: an identifier keeps its original form and gains its equivalent spellings.
/// </summary>
public static partial class QueryNormalizer
{
    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","and","for","are","was","were","with","what","which","who","how","why","when","where","does","did","my","you","your",
        "from","about","can","should","would","there","their","this","that","into","have","has","had","been","any","all","use","used","using",
        "a","an","of","to","in","on","is","be","by","as","at","it","or","do","me","i","we","our","its","not","no",
        "uses","through","via","also","like","then","than","them","they","will","just"
    };

    public static NormalizedQuery Normalize(string query)
    {
        var original = query ?? "";
        var lower = original.ToLowerInvariant();
        var identifiers = new List<QueryIdentifier>();
        var covered = new List<(int Start, int End)>();

        foreach (Match m in Identifier().Matches(lower))
        {
            var text = m.Value.Trim().TrimEnd('.');
            if (!text.Any(char.IsDigit) || text.Length < 2) continue;
            var parts = Parts().Matches(text).Select(p => p.Value).ToList();
            // "is m3", "with v2": a stop word before a short identifier is not part of it.
            if (parts.Count > 1 && Stop.Contains(parts[0])) { parts = parts.Skip(1).ToList(); text = string.Join(" ", parts); }
            if (parts.Count == 0 || !text.Any(char.IsDigit)) continue;
            var variants = new List<string> { text };
            if (parts.Count > 1)
            {
                variants.Add(string.Join(" ", parts));
                variants.Add(string.Join("-", parts));
                variants.Add(string.Concat(parts));
            }
            // ".NET 10" also written ".net10"/"net 10"; keep the dotted form too.
            if (text.StartsWith('.')) variants.Add(text.TrimStart('.'));
            identifiers.Add(new(original.Substring(m.Index, Math.Min(m.Length, original.Length - m.Index)).Trim(), string.Join(" ", parts), variants.Distinct().ToList(), parts));
            covered.Add((m.Index, m.Index + m.Length));
        }

        var terms = new List<QueryTerm>();
        foreach (var id in identifiers) terms.Add(new(id.Canonical, id.Variants, true));
        foreach (Match w in Word().Matches(lower))
        {
            if (covered.Any(c => w.Index >= c.Start && w.Index < c.End)) continue;
            var t = w.Value;
            if (t.Length < 3 || Stop.Contains(t)) continue;
            if (terms.Any(x => x.Text == t)) continue;
            terms.Add(new(t, [t], false));
        }
        return new(original, Whitespace().Replace(lower, " ").Trim(), terms, identifiers);
    }

    /// <summary>Extra FTS5 phrases for multi-part identifiers ("bge m3" matches "bge-m3", "BGE M3"), joined forms ("bgem3").</summary>
    public static IEnumerable<string> FtsPhrases(NormalizedQuery q) =>
        q.Identifiers.SelectMany(i => i.Parts.Count > 1 ? new[] { string.Join(" ", i.Parts), string.Concat(i.Parts) } : new[] { i.Parts[0] }).Distinct();

    /// <summary>Whether <paramref name="normalizedText"/> (lower case) contains the term in any of its forms.</summary>
    public static bool Contains(string normalizedText, QueryTerm term) =>
        term.Variants.Any(v => term.IsIdentifier ? ContainsToken(normalizedText, v) : normalizedText.Contains(v, StringComparison.Ordinal));

    /// <summary>Token-bounded containment: "m3" in "bge-m3" yes, "m3" in "m35" no.</summary>
    private static bool ContainsToken(string text, string v)
    {
        for (var i = text.IndexOf(v, StringComparison.Ordinal); i >= 0; i = text.IndexOf(v, i + 1, StringComparison.Ordinal))
        {
            var before = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            var end = i + v.Length;
            var after = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (before && after) return true;
        }
        return false;
    }

    // An identifier: letters/dots then an optional separator then digits (bge-m3, gpt-6, .net 10, fts5, m3, v2),
    // or a word followed by a version number (qdrant 1.20.3). A plain year or number alone is not an identifier.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:\.[\p{L}]+ ?\d+(?:\.\d+)*|[\p{L}]+ \d+(?:\.\d+)+|[\p{L}]+[\-_ ][\p{L}]{1,2}\d[\p{L}\d]{0,2}|[\p{L}]+[\-_]\d+(?:\.\d+)*[\p{L}]*|[\p{L}]+\d[\p{L}\d]*(?:\.\d+)*)(?![\p{L}\p{N}])")]
    private static partial Regex Identifier();
    [GeneratedRegex(@"[\p{L}\p{N}]+(?:\.\d+)*")] private static partial Regex Parts();
    [GeneratedRegex(@"[\p{L}\p{N}]+")] private static partial Regex Word();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
}
