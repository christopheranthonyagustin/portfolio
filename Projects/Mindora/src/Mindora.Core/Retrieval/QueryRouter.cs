using System.Text.RegularExpressions;

namespace Mindora.Core.Retrieval;

public enum RetrievalStrategy
{
    NoRetrieval,
    DirectLookup,
    Hybrid,
    Graph,
    Agentic
}

public sealed record RouteDecision(RetrievalStrategy Strategy, string Reason);

/// <summary>Chooses the least expensive adequate strategy (SRS 11). Deterministic and explainable.</summary>
public static partial class QueryRouter
{
    public static RouteDecision Route(string query, Func<string, bool>? mentionsKnownEntity = null)
    {
        var q = query.Trim();
        var lower = q.ToLowerInvariant();
        var words = Words().Matches(lower).Count;
        var personal = Personal().IsMatch(lower) || (mentionsKnownEntity?.Invoke(q) ?? false);

        if (q.Length == 0) return new(RetrievalStrategy.NoRetrieval, "Empty query.");

        // Exact lookups: quoted phrase, tag, path/file name, "open/show note X".
        if (Quoted().IsMatch(q) || Tag().IsMatch(q) || FileName().IsMatch(q) || OpenNote().IsMatch(lower))
            return new(RetrievalStrategy.DirectLookup, "Exact reference (quoted phrase, tag, file or note name): direct lookup is sufficient.");

        // Complex / multi-step research.
        var questionMarks = q.Count(c => c == '?');
        var complexHits = Complex().Matches(lower).Count;
        if (questionMarks > 1 || complexHits >= 2 || (complexHits >= 1 && words > 14) || words > 35)
            return new(RetrievalStrategy.Agentic, $"Multi-part or comparative question ({complexHits} complexity cue(s), {questionMarks} question mark(s), {words} words): bounded agentic retrieval.");

        // Connected / multi-hop.
        if (Relational().IsMatch(lower))
            return new(RetrievalStrategy.Graph, "Asks about relationships/connections: graph-enhanced retrieval over links and tags.");

        // General knowledge with no personal context.
        if (!personal && !ProjectKnowledgeQuestion().IsMatch(lower) && General().IsMatch(lower) && words <= 8)
            return new(RetrievalStrategy.NoRetrieval, "General definition question without personal context: personal knowledge not needed.");

        return new(RetrievalStrategy.Hybrid, "Default: hybrid dense + lexical retrieval.");
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")] private static partial Regex Words();
    [GeneratedRegex(@"""[^""]{3,}""|“[^”]{3,}”")] private static partial Regex Quoted();
    [GeneratedRegex(@"(?:^|\s)#[\p{L}_][\p{L}\p{N}_/\-]*")] private static partial Regex Tag();
    [GeneratedRegex(@"[\w\-]+\.(md|pdf|docx|xlsx|txt|html?)\b", RegexOptions.IgnoreCase)] private static partial Regex FileName();
    [GeneratedRegex(@"^(open|show|find|get)\s+(the\s+)?(note|file|page|document)\b")] private static partial Regex OpenNote();
    [GeneratedRegex(@"\b(compare|comparison|versus|vs\.?|differences?|trade-?offs?|pros and cons|timeline|history of|evolution|summari[sz]e (all|everything)|across|step[- ]by[- ]step|plan for|why did|how did .* change|contradict|conflict|evaluate|assess|and also)\b")] private static partial Regex Complex();
    [GeneratedRegex(@"\b(related|relationship|connected|connection|linked|links? (to|between)|depends? on|dependenc|which (notes|projects) (mention|use|reference)|between)\b")] private static partial Regex Relational();
    [GeneratedRegex(@"\b(my|mine|i|i've|i'm|me|we|our|portfolio|vault|notes?|projects?|cv|resume|learned|worked|built)\b")] private static partial Regex Personal();
    [GeneratedRegex(@"^(what is|what's|what are|define|definition of|meaning of|how many|convert)\b")] private static partial Regex General();
    [GeneratedRegex(@"\b(architecture|system design|technology stack|tech stack|api|integration|implementation|implemented|migration|migrate|status|outstanding issues?|risks?|dependencies|blockers?|decisions?|previous decision|current system|project)\b", RegexOptions.IgnoreCase)] private static partial Regex ProjectKnowledgeQuestion();
}
