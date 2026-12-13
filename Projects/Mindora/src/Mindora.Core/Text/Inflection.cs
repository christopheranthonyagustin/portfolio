using Mindora.Core.Retrieval;

namespace Mindora.Core.Text;

/// <summary>
/// Inflection-tolerant word matching for evidence checks (remediation 2026-12-14, P1/P2). A claim that says "combines" or
/// "reranks" is not unsupported because its source says "combined" and "reranked", and a question that asks what "happens"
/// is not uncovered by a passage that says "happen". Only regular English suffixes are removed (s, es, ed, ing, er, ion and
/// a final e), only from words of five letters or more, and a stem must keep at least four letters; the stem must start a
/// word of the text. Identifiers, figures and names are never stemmed: they keep exact matching.
/// </summary>
public static class Inflection
{
    private static readonly string[] Suffixes = ["ations", "ation", "ings", "ing", "ions", "ion", "ies", "ers", "er", "es", "ed", "s", "e"];

    /// <summary>The stem of a lower-case word, or the word itself when it is short or has no regular suffix.</summary>
    public static string Stem(string word)
    {
        if (word.Length < 5 || !word.All(char.IsLetter)) return word;
        foreach (var s in Suffixes)
        {
            if (!word.EndsWith(s, StringComparison.Ordinal) || word.Length - s.Length < 4) continue;
            var stem = word[..^s.Length];
            if (s == "ies") stem += "y";
            // "combine" → "combin", so that "combined", "combines" and "combination" meet at the same stem.
            if (stem.Length > 4 && stem.EndsWith('e')) stem = stem[..^1];
            // "planned" → "plann" → "plan"; "running" → "runn" → "run" (only when the stem stays at least four letters long).
            if (stem.Length > 4 && stem[^1] == stem[^2] && !"aeiouls".Contains(stem[^1])) stem = stem[..^1];
            return stem;
        }
        return word;
    }

    /// <summary>The normalized (lower-case) text contains the term exactly (in any of its forms) or, for a plain word, a word
    /// that starts with the same stem.</summary>
    public static bool Contains(string normalizedText, QueryTerm term)
    {
        if (QueryNormalizer.Contains(normalizedText, term)) return true;
        if (term.IsIdentifier || term.Text.Any(char.IsDigit)) return false;
        var stem = Stem(term.Text);
        return stem.Length >= 4 && stem != term.Text && StartsWord(normalizedText, stem);
    }

    /// <summary>A word of the text starts with <paramref name="stem"/>.</summary>
    public static bool StartsWord(string text, string stem)
    {
        for (var i = text.IndexOf(stem, StringComparison.Ordinal); i >= 0; i = text.IndexOf(stem, i + 1, StringComparison.Ordinal))
            if (i == 0 || !char.IsLetterOrDigit(text[i - 1])) return true;
        return false;
    }

    /// <summary>Plain-word variant of <see cref="Contains(string, QueryTerm)"/>.</summary>
    public static bool ContainsWord(string normalizedText, string word) => Contains(normalizedText, new QueryTerm(word, [word], false));
}
