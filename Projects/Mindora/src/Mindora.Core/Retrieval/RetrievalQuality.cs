using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Core.Retrieval;

/// <summary>What a caller leaves out of retrieval. Exclusion happens before candidate selection, not after ranking (fix 1).</summary>
public sealed record RetrievalRequest(bool ExcludeChats = false, Func<RetrievedChunk, bool>? Exclude = null)
{
    public static readonly RetrievalRequest All = new();
    public bool Excludes(RetrievedChunk c) => (ExcludeChats && IsChat(c)) || (Exclude?.Invoke(c) ?? false);
    public bool Any => ExcludeChats || Exclude is not null;
    public static bool IsChat(RetrievedChunk c) => c.Kind == SourceKind.ConversationTurn || c.SourceUri.StartsWith("conv:", StringComparison.Ordinal);
}

/// <summary>
/// Structured account of one retrieval (fix 2): which stages ran, how many candidates each produced, what was excluded or
/// rejected and why. <see cref="Execution"/> never says "hybrid" when the dense half did not run.
/// </summary>
/// <summary>How common each query term is in the index (chunks containing it, of all chunks). A term found almost everywhere
/// ("mindora" in this vault) says little; a rare one ("pinecone", "mongolia") is what the question is about. Added 2026-12-13
/// after the benchmark showed natural-language questions ranked by their most common word.</summary>
public sealed record TermRarity(long Total, IReadOnlyDictionary<string, long> DocumentFrequency)
{
    public double Weight(string term) => DocumentFrequency.TryGetValue(term, out var df) ? Math.Log(1 + (Total + 1.0) / (df + 1.0)) : 1.0;
    public long Df(string term) => DocumentFrequency.TryGetValue(term, out var df) ? df : -1;
    /// <summary>The share of the query's weight that <paramref name="covered"/> carries.</summary>
    public double Coverage(IReadOnlyList<QueryTerm> terms, Func<QueryTerm, bool> covered)
    {
        var total = terms.Sum(t => Weight(t.Text));
        return total <= 0 ? 0 : terms.Where(covered).Sum(t => Weight(t.Text)) / total;
    }
    /// <summary>The most specific term: the rarest in the index.</summary>
    public QueryTerm? Anchor(IReadOnlyList<QueryTerm> terms) => terms.Count == 0 ? null : terms.MaxBy(t => Weight(t.Text));
}

public sealed class RetrievalDiagnostics
{
    public string Query { get; set; } = "";
    public string NormalizedQuery { get; set; } = "";
    public List<string> Identifiers { get; set; } = [];
    public string? Route { get; set; }
    public string? RouteReason { get; set; }
    public string Strategy { get; set; } = "";
    public string FtsQuery { get; set; } = "";
    public int LexicalCandidates { get; set; }
    public int DenseCandidates { get; set; }
    public int ExcludedChatCandidates { get; set; }
    public int ExcludedByFilter { get; set; }
    /// <summary>Chunks containing each query term (rarity weighting of coverage).</summary>
    public Dictionary<string, long>? TermDocumentFrequency { get; set; }
    public int CandidatesAfterFiltering { get; set; }
    public int FusedCandidates { get; set; }
    public int RerankedCandidates { get; set; }
    public int RejectedLowRelevance { get; set; }
    public int DuplicatesCollapsed { get; set; }
    public int BelowEvidenceThreshold { get; set; }
    public int FinalResults { get; set; }
    public bool? DenseExecuted { get; set; }
    public string? DenseError { get; set; }
    public bool KeywordOnlyFallback { get; set; }
    public string Fusion { get; set; } = "";
    public string Reranker { get; set; } = "";
    public double LatencyMs { get; set; }
    public List<string> Warnings { get; set; } = [];

    /// <summary>hybrid | lexical_only_fallback | lexical_only | dense_only | direct_lookup | graph | unknown.</summary>
    public string Execution => Strategy switch
    {
        "DirectLookup" => "direct_lookup",
        "Graph" => "graph",
        _ when DenseExecuted is null => "unknown",
        _ when KeywordOnlyFallback => "lexical_only_fallback",
        _ when DenseExecuted == true && LexicalCandidates == 0 && DenseCandidates > 0 => "dense_only",
        _ when DenseExecuted == true => "hybrid",
        _ => "lexical_only"
    };

    /// <summary>found | no_candidates | all_excluded | all_rejected (relevance or evidence threshold).</summary>
    public string Outcome => FinalResults > 0 ? "found"
        : LexicalCandidates + DenseCandidates == 0 ? "no_candidates"
        : CandidatesAfterFiltering == 0 ? "all_excluded"
        : "all_rejected";
}

public sealed record RetrievalResult(List<RetrievedChunk> Chunks, RetrievalDiagnostics Diagnostics);

/// <summary>Result-level quality rules (fixes 4 and 5). They reorder and hide results; they never delete anything stored.</summary>
public static class RetrievalQuality
{
    /// <summary>
    /// Fix 4. A short keyword query ("m3", "Qdrant", "bge m3") is answered by passages that contain one of its terms (in any
    /// equivalent form). A dense-only neighbour that contains none of them is a semantic guess, not a match: it is rejected
    /// here. Longer, natural-language queries are left to the reranker and the evidence threshold, where meaning matters
    /// more than exact words.
    /// </summary>
    public static List<RetrievedChunk> ApplyShortQueryFloor(NormalizedQuery q, List<RetrievedChunk> ranked, out int rejected)
    {
        rejected = 0;
        if (!q.IsShort) return ranked;
        var kept = new List<RetrievedChunk>(ranked.Count);
        foreach (var c in ranked)
        {
            var text = Fingerprints.Normalize(c.Text + " " + c.Title + " " + c.Section);
            if (q.Terms.Any(t => QueryNormalizer.Contains(text, t))) kept.Add(c);
            else rejected++;
        }
        return kept;
    }

    /// <summary>
    /// Fix 5. Near-identical passages (backup copies, .docx and .md exports, repeated chat answers) occupy one result slot:
    /// the best-ranked one stays, preferring a non-backup and better-status source, and the others are listed in
    /// <see cref="RetrievedChunk.AlsoIn"/>. Near-duplicates that disagree (a changed figure or date) are both kept.
    /// </summary>
    public static List<RetrievedChunk> CollapseDuplicates(List<RetrievedChunk> ranked, double threshold, out int collapsed)
    {
        collapsed = 0;
        if (threshold <= 0 || ranked.Count < 2) return ranked;
        var kept = new List<(RetrievedChunk Chunk, HashSet<ulong> Shingles)>();
        foreach (var c in ranked)
        {
            var sh = Fingerprints.Shingles(c.Text, 3);
            var match = -1;
            for (var i = 0; i < kept.Count && match < 0; i++)
            {
                var k = kept[i];
                var sim = sh.Count == 0 || k.Shingles.Count == 0
                    ? (Fingerprints.Normalize(k.Chunk.Text) == Fingerprints.Normalize(c.Text) ? 1 : 0)
                    : Fingerprints.Jaccard(k.Shingles, sh);
                if (sim >= threshold && !Dedup.DedupEngine.LooksConflicting(k.Chunk.Text, c.Text)) match = i;
            }
            if (match < 0) { kept.Add((c, sh)); continue; }
            collapsed++;
            var (rep, repSh) = kept[match];
            var (winner, loser) = Authority(c) > Authority(rep) ? (c, rep) : (rep, c);
            if (!ReferenceEquals(winner, rep)) winner.Score = Math.Max(winner.Score, rep.Score);
            winner.AlsoIn = [.. (winner.AlsoIn ?? []), Where(loser), .. (loser.AlsoIn ?? [])];
            kept[match] = (winner, ReferenceEquals(winner, rep) ? repSh : sh);
        }
        return kept.Select(k => k.Chunk).ToList();
    }

    /// <summary>A copy in a backup, archive or restore-point folder is the least authoritative of equal texts.</summary>
    public static bool IsBackupPath(string uri) =>
        uri.Contains("backup", StringComparison.OrdinalIgnoreCase) || uri.Contains("restore-point", StringComparison.OrdinalIgnoreCase)
        || uri.Contains("/archive/", StringComparison.OrdinalIgnoreCase) || uri.Contains("\\archive\\", StringComparison.OrdinalIgnoreCase)
        || uri.Contains(" - copy", StringComparison.OrdinalIgnoreCase) || uri.Contains("(copy)", StringComparison.OrdinalIgnoreCase);

    private static int Authority(RetrievedChunk c) =>
        (IsBackupPath(c.SourceUri) ? 0 : 100) + c.Status switch
        {
            EvidenceStatus.Verified => 50, EvidenceStatus.Corroborated => 40, EvidenceStatus.Unverified => 20, EvidenceStatus.Opinion => 15,
            EvidenceStatus.Disputed => 10, EvidenceStatus.Outdated => 5, _ => 0
        } + c.Kind switch { SourceKind.Document => 3, SourceKind.VaultNote => 2, SourceKind.ConversationTurn => 0, _ => 1 };

    private static string Where(RetrievedChunk c) => $"chunk:{c.ChunkId} ({c.SourceUri})";
}
