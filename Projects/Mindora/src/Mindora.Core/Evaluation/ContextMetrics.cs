using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;

namespace Mindora.Core.Evaluation;

/// <summary>How good the assembled LLM context is for one query.</summary>
public sealed record ContextEvaluation
{
    /// <summary>Required judgments (grade 2-3) satisfied by the context / required judgments.</summary>
    public double EvidenceCoverage { get; init; }
    /// <summary>Context chunks that satisfy any judgment / context chunks.</summary>
    public double ContextRelevance { get; init; }
    /// <summary>Context chunks whose text largely repeats another selected chunk (word-shingle Jaccard ≥ 0.8).</summary>
    public int RedundantChunks { get; init; }
    /// <summary>Context chunks with complete provenance (source, title, and page/sheet where the format has them).</summary>
    public double ProvenanceComplete { get; init; }
    /// <summary>For conflict queries: every disagreeing source is in the context (null otherwise).</summary>
    public bool? ConflictsPreserved { get; init; }
    public double BudgetUse { get; init; }
    public int EstimatedTokens { get; init; }
    public int Chunks { get; init; }
    /// <summary>Required judgments that were retrieved and graded but cut by the context budget.</summary>
    public int TruncationLosses { get; init; }
    /// <summary>Required judgments never retrieved into the graded evidence (a retrieval failure, not a context failure).</summary>
    public int RetrievalMisses { get; init; }
}

public static class ContextMetrics
{
    public static ContextEvaluation Evaluate(BenchmarkQuery q, IReadOnlyList<RetrievedChunk> graded, AssembledContext context)
    {
        var required = q.Relevant.Select((j, i) => (j, i)).Where(x => x.j.Required).ToList();
        bool InList(IEnumerable<RetrievedChunk> list, Judgment j) => list.Any(j.IsSatisfiedBy);
        var inContext = required.Count(x => InList(context.Chunks, x.j));
        var inGraded = required.Count(x => InList(graded, x.j));
        var truncated = required.Count(x => InList(graded, x.j) && !InList(context.Chunks, x.j));

        var shingles = context.Chunks.Select(c => Fingerprints.Shingles(c.Text, 3)).ToList();
        var redundant = 0;
        for (var i = 1; i < shingles.Count; i++)
            if (Enumerable.Range(0, i).Any(k => Fingerprints.Jaccard(shingles[k], shingles[i]) >= 0.8)) redundant++;

        bool? conflicts = null;
        if (q.Conflict)
        {
            var sources = q.Relevant.Select(j => j.SourceIdentity).Distinct().ToList();
            conflicts = sources.All(s => context.Chunks.Any(c => string.Equals(c.SourceUri, s, StringComparison.OrdinalIgnoreCase)));
        }

        return new ContextEvaluation
        {
            EvidenceCoverage = required.Count == 0 ? 1 : (double)inContext / required.Count,
            ContextRelevance = context.Chunks.Count == 0 ? 0 : (double)context.Chunks.Count(c => q.Relevant.Any(j => j.IsSatisfiedBy(c))) / context.Chunks.Count,
            RedundantChunks = redundant,
            ProvenanceComplete = context.Chunks.Count == 0 ? 1 : (double)context.Chunks.Count(HasProvenance) / context.Chunks.Count,
            ConflictsPreserved = conflicts,
            BudgetUse = context.CharBudget == 0 ? 0 : (double)context.CharsUsed / context.CharBudget,
            EstimatedTokens = context.EstimatedTokens,
            Chunks = context.Chunks.Count,
            TruncationLosses = truncated,
            RetrievalMisses = required.Count - inGraded
        };
    }

    public static bool HasProvenance(RetrievedChunk c)
    {
        if (string.IsNullOrWhiteSpace(c.SourceUri) || string.IsNullOrWhiteSpace(c.Title)) return false;
        var ext = Path.GetExtension(c.SourceUri).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => c.Page is not null,
            ".xlsx" or ".xlsm" => c.Sheet is not null,
            _ => true
        };
    }
}
