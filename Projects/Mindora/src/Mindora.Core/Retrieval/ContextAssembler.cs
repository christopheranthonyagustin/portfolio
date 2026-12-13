using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Core.Retrieval;

public sealed record ContextOptions(int CharBudget = 9000, double DedupThreshold = 0, bool ParentExpansion = false);

/// <summary>What context assembly did with each candidate (diagnostics and evaluation).</summary>
public sealed record ContextDecision(long ChunkId, string Outcome, string Reason);

public sealed record AssembledContext(IReadOnlyList<RetrievedChunk> Chunks, IReadOnlyList<ContextDecision> Decisions, int CharsUsed, int CharBudget)
{
    /// <summary>Rough token estimate (characters / 4; good enough for budget planning, not exact for any tokenizer).</summary>
    public int EstimatedTokens => Tokens.Estimate(CharsUsed);
}

public static class Tokens
{
    public static int Estimate(int chars) => (chars + 3) / 4;
    public static int Estimate(string text) => Estimate(text.Length);
}

/// <summary>
/// Builds the LLM context from graded evidence, in rank order, within a character budget. The production default is
/// the original greedy behaviour (stop at the first chunk that does not fit). Optional: drop near-duplicate chunks and
/// expand a chunk to its parent section. Conflicting chunks from different sources are never dropped as duplicates.
/// </summary>
public static class ContextAssembler
{
    /// <param name="parentOf">Returns the whole parent section for a chunk (or null), used when ParentExpansion is on.</param>
    public static AssembledContext Assemble(IReadOnlyList<RetrievedChunk> evidence, ContextOptions o, Func<RetrievedChunk, RetrievedChunk?>? parentOf = null)
    {
        var list = new List<RetrievedChunk>();
        var decisions = new List<ContextDecision>();
        var shingles = new List<HashSet<ulong>>();
        var used = 0;
        var stopped = false;
        foreach (var candidate in evidence)
        {
            if (stopped) { decisions.Add(new(candidate.ChunkId, "omitted", "budget exhausted")); continue; }
            var c = candidate;
            if (o.ParentExpansion && parentOf is not null && parentOf(c) is { } parent && parent.Text.Length > c.Text.Length
                && used + parent.Text.Length <= o.CharBudget && !list.Any(x => x.SourceId == parent.SourceId && x.Section == parent.Section && x.Text.Length >= parent.Text.Length))
            {
                c = parent with { Score = c.Score, DenseScore = c.DenseScore, LexicalScore = c.LexicalScore, Retriever = c.Retriever + "+parent", FusedScore = c.FusedScore };
                decisions.Add(new(candidate.ChunkId, "expanded", $"replaced by its parent section ({parent.Text.Length} chars)"));
            }
            if (list.Any(x => x.SourceId == c.SourceId && x.Section == c.Section && x.Text.Contains(c.Text, StringComparison.Ordinal)))
            {
                decisions.Add(new(candidate.ChunkId, "dropped", "already contained in a selected parent section"));
                continue;
            }
            var sh = o.DedupThreshold > 0 ? Fingerprints.Shingles(c.Text, 3) : null;
            if (sh is not null)
            {
                var dup = shingles.Select((s, i) => (Sim: Fingerprints.Jaccard(s, sh), I: i)).Where(x => x.Sim >= o.DedupThreshold).OrderByDescending(x => x.Sim).FirstOrDefault();
                // A near-duplicate from another source that disagrees is a conflict: keep both so the answer can show it.
                if (dup.Sim >= o.DedupThreshold && dup.Sim > 0 && (list[dup.I].SourceId == c.SourceId || !Dedup.DedupEngine.LooksConflicting(list[dup.I].Text, c.Text)))
                {
                    decisions.Add(new(candidate.ChunkId, "dropped", $"redundant with chunk {list[dup.I].ChunkId} ({dup.Sim:P0} overlap)"));
                    continue;
                }
            }
            if (used + c.Text.Length > o.CharBudget && list.Count > 0)
            {
                decisions.Add(new(candidate.ChunkId, "omitted", $"does not fit the remaining budget ({o.CharBudget - used} of {o.CharBudget} chars left, needs {c.Text.Length})"));
                stopped = true;
                continue;
            }
            list.Add(c);
            if (sh is not null) shingles.Add(sh);
            used += c.Text.Length;
            if (!decisions.Any(d => d.ChunkId == candidate.ChunkId)) decisions.Add(new(candidate.ChunkId, "included", $"rank {list.Count}"));
        }
        return new(list, decisions, used, o.CharBudget);
    }
}
