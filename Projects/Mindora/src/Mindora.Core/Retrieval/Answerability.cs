using Mindora.Core.Dedup;
using Mindora.Core.Text;
using Mindora.Core.Model;

namespace Mindora.Core.Retrieval;

/// <summary>
/// Does the graded evidence mention what the question is about? A relevance score above the threshold only says a chunk
/// resembles the question; "What is my blood type?" resembles every CV and health note. This check asks whether each
/// content word of the question (or, for a personal-record field, one of the field's record labels) occurs in the evidence.
/// Found in the benchmark of 2026-12-06: 0 of 5 questions with no answer in the vault were recognised as unanswerable.
/// </summary>
public static class Answerability
{
    /// <param name="Coverage">Share of the question's content words found in the evidence (0-1; 1 when it has none).</param>
    /// <param name="Missing">Content words of the question that no evidence chunk contains.</param>
    public sealed record Result(double Coverage, IReadOnlyList<string> Missing, int Terms)
    {
        public bool AllCovered => Missing.Count == 0;
        /// <summary>Reject weak lexical matches while allowing one paraphrased detail in longer natural questions.</summary>
        public bool SufficientForAnswer => Terms < 2 || Coverage >= 0.4;
    }

    public static Result Assess(string query, IReadOnlyList<RetrievedChunk> evidence)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in evidence)
            foreach (var t in Fingerprints.Tokens(c.Text + " " + c.Title + " " + c.Section)) words.Add(t);

        // Words inside a personal-field phrase ("birthday", "where do I live") are answered by the record's labels.
        var fields = PersonalVocabulary.FieldMatches(query);
        var terms = Fusion.QueryTerms(query).Where(t => !Generic.Contains(t)).ToList();
        if (terms.Count == 0) return new Result(1, [], 0);

        var missing = new List<string>();
        foreach (var t in terms)
        {
            if (Has(words, t)) continue;
            var field = fields.FirstOrDefault(f => f.Phrase.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (field.Labels is not null && Fusion.QueryTerms(field.Labels).Any(l => Has(words, l))) continue;
            missing.Add(t);
        }
        return new Result(Math.Round(1 - (double)missing.Count / terms.Count, 4), missing, terms.Count);
    }

    /// <summary>Whole word, with up to two trailing letters ("score" matches "scores", "date" does not match "updates").</summary>
    private static bool Has(HashSet<string> words, string t) =>
        words.Contains(t) || words.Any(w => w.Length - t.Length is > 0 and <= 2 && w.StartsWith(t, StringComparison.Ordinal))
        || (t.Length > 4 && words.Contains(t[..^1])); // "certificates" vs "certificate"

    /// <summary>Question words that say nothing about the topic.</summary>
    public static bool IsGeneric(string term) => Generic.Contains(term);

    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "me", "mine", "myself", "get", "got", "tell", "know", "list", "show", "give", "find", "listed", "say", "says", "said",
        "many", "much", "long", "ever", "still", "also", "just", "some", "one", "ones", "thing", "things", "kind", "way",
        "what", "which", "who", "where", "when", "why", "how", "is", "are", "was", "were", "the", "and", "but", "for", "from",
        "a", "an", "this", "that", "has", "have", "had", "did", "does", "do", "can", "could", "would", "should", "will", "be",
        "been", "being", "documented", "document", "current", "previous", "demonstrated", "explain", "describe"
    };
}
