using System.Globalization;
using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;

namespace Mindora.Core.Evidence;

/// <summary>Whether retrieved evidence addresses the question. This is separate from retrieval relevance and from truth.</summary>
public enum EvidenceSufficiency { Sufficient, Partial, Conflicting, Insufficient, NoRelevantEvidence }

/// <summary>Source facts the chunk does not carry (from the source registry).</summary>
public sealed record SourceInfo(string? Modified, string? Ingested, int Version);

/// <summary>One evidence item with its provenance and a transparent quality account.</summary>
public sealed record EvidenceItem(long ChunkId, long SourceId, string SourceUri, string Title, string? Location, string SourceType, string Status,
    string Authority, IReadOnlyList<string> Classification, string Freshness, double Relevance, double Quality, string? SourceModified, string? Ingested, int? Version,
    string Retriever, double Score, IReadOnlyList<string> Notes);

/// <param name="Conflicts">Strong conflicts: two versions of one statement with a different figure, date or polarity. They make the evidence Conflicting.</param>
/// <param name="PossibleConflicts">Weaker signals shown for disclosure only: the existing polarity/value heuristic across different passages, and sources marked Disputed.</param>
public sealed record EvidenceReport(EvidenceSufficiency Sufficiency, double Coverage, IReadOnlyList<string> Missing, IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Reasons, IReadOnlyList<EvidenceItem> Items)
{
    public IReadOnlyList<string> PossibleConflicts { get; init; } = [];
}

/// <summary>
/// Evidence quality and sufficiency (Evidence Intelligence, 2026-12-13). Rule-based and documented, no model call:
/// <list type="bullet">
/// <item>Authority: original document &gt; owner's note &gt; generated note &gt; conversation (AI assistant turn lowest); a copy in a backup
/// folder is "copy". Status Verified/Corroborated raises, Disputed/Incorrect/Outdated lowers.</item>
/// <item>Quality = 0.5·relevance (share of query terms in the passage) + 0.3·authority + 0.2·status. A high similarity score never
/// raises quality on its own.</item>
/// <item>Sufficiency: no passages → NoRelevantEvidence; union term coverage below 0.5 → Insufficient; a conflict or a Disputed
/// passage → Conflicting; a direct passage (coverage ≥ 0.6) from an authoritative, non-disputed source → Sufficient; otherwise Partial.</item>
/// </list>
/// "Sufficient" means the passages address every part of the question; it does not mean a claim is true.
/// </summary>
public static partial class EvidenceAssessor
{
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    { "tell", "show", "give", "list", "find", "explain", "describe", "know", "mindora", "please", "information", "details", "about",
      // Words that frame a question rather than name its subject (remediation 2026-12-14, P2: "what happens", "how does it handle").
      "happen", "happens", "happened", "become", "becomes", "became", "different", "difference", "differences", "handle", "handles", "handled",
      "still", "way", "ways", "work", "works", "able", "possible", "currently", "right", "true" };

    public static EvidenceReport Assess(string query, IReadOnlyList<RetrievedChunk> evidence, IReadOnlyDictionary<long, SourceInfo>? sources = null, DateTimeOffset? now = null, TermRarity? rarity = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var terms = QueryNormalizer.Normalize(query).Terms.Where(t => !Generic.Contains(t.Text)).ToList();
        var items = new List<EvidenceItem>();
        var covered = new HashSet<string>();
        foreach (var c in evidence)
        {
            // The source path names the project ("projects/orion/...") and equivalent terms count ("down" = "unavailable"), remediation 2026-12-14 (P2).
            var text = Equivalents.Expand(Fingerprints.Normalize(c.Text + " " + c.Title + " " + c.Section + " " + System.Text.RegularExpressions.Regex.Replace(c.SourceUri, @"^[a-z]+:|[/_\-.]", " ")));
            var hit = terms.Where(t => Inflection.Contains(text, t)).Select(t => t.Text).ToList();
            foreach (var h in hit) covered.Add(h);
            var relevance = terms.Count == 0 ? 0 : (double)hit.Count / terms.Count;
            SourceInfo? info = sources is not null && sources.TryGetValue(c.SourceId, out var si) ? si : null;
            var (authority, aw) = Authority(c);
            var sw = StatusWeight(c.Status);
            var notes = new List<string>();
            if (c.Status is EvidenceStatus.Disputed) notes.Add("disputed: shown, not treated as established");
            if (c.Status is EvidenceStatus.Outdated or EvidenceStatus.Incorrect) notes.Add($"marked {c.Status}: historical, not current");
            if (authority == "ai_conversation") notes.Add("an AI assistant's statement in a chat: a claim, not a source");
            if (authority == "copy") notes.Add("a copy in a backup or archive folder");
            items.Add(new(c.ChunkId, c.SourceId, c.SourceUri, c.Title, c.Page is { } p ? "p." + p : c.Sheet is { } s ? "sheet " + s : c.Section,
                c.Kind.ToString(), c.Status.ToString(), authority, Classify(c), Freshness(c, info, at), Math.Round(relevance, 2),
                Math.Round(0.5 * relevance + 0.3 * aw + 0.2 * sw, 2), info?.Modified, info?.Ingested, info?.Version, c.Retriever, Math.Round(c.Score, 4), notes));
        }

        var coverage = terms.Count == 0 ? (evidence.Count > 0 ? 1 : 0) : rarity is null ? (double)covered.Count / terms.Count
            : rarity.Coverage(terms, t => covered.Contains(t.Text));
        // A question term that appears in no indexed source ("Pinecone", "Mongolia") cannot be answered from the vault: the
        // evidence is at most Insufficient, and NoRelevantEvidence when the rest of the question is mostly uncovered too.
        var absent = rarity is null || terms.Count < 2 ? [] : terms.Where(t => rarity.Df(t.Text) == 0).ToList();
        var missing = terms.Where(t => !covered.Contains(t.Text)).Select(t => t.Text).ToList();
        // Calibrated on the real index (2026-12-13): the generic polarity heuristic and Disputed marks (set by ingestion when a
        // near-duplicate with other values arrived) fired on most technical queries, so they are disclosed, not decisive.
        var possible = QueryEngine.FindConflicts(evidence).ToList();
        foreach (var d in items.Where(i => i.Status == nameof(EvidenceStatus.Disputed)))
            possible.Add($"\"{d.Title}\" is marked Disputed");
        var conflicts = new List<string>();
        // Versions of one statement that differ in a figure, date or polarity (an old note and its replacement).
        for (var i = 0; i < evidence.Count; i++)
            for (var j = i + 1; j < evidence.Count; j++)
            {
                var (a, b) = (evidence[i], evidence[j]);
                if (a.SourceId == b.SourceId || items[i].Relevance < 0.5 || items[j].Relevance < 0.5) continue;
                if (Fingerprints.Jaccard(Fingerprints.Shingles(a.Text, 2), Fingerprints.Shingles(b.Text, 2)) < 0.4 || !Dedup.DedupEngine.LooksConflicting(a.Text, b.Text)) continue;
                var line = $"\"{a.Title}\" ({a.Status}) and \"{b.Title}\" ({b.Status}) state different values";
                if (!conflicts.Contains(line)) conflicts.Add(line);
            }
        var reasons = new List<string>();
        EvidenceSufficiency verdict;
        if (evidence.Count == 0) { verdict = EvidenceSufficiency.NoRelevantEvidence; reasons.Add("no passage was retrieved"); }
        else if (terms.Count > 0 && covered.Count == 0) { verdict = EvidenceSufficiency.NoRelevantEvidence; reasons.Add("no retrieved passage contains any term of the question"); }
        else if (absent.Count > 0 && (rarity!.Coverage(terms.Except(absent).ToList(), t => covered.Contains(t.Text)) < 0.5)) { verdict = EvidenceSufficiency.NoRelevantEvidence; reasons.Add($"{string.Join(", ", absent.Select(t => "\"" + t.Text + "\""))} appears in no indexed source, and the rest of the question is mostly not covered either"); }
        else if (absent.Count > 0) { verdict = EvidenceSufficiency.Insufficient; reasons.Add($"{string.Join(", ", absent.Select(t => "\"" + t.Text + "\""))} appears in no indexed source: that part cannot be answered from the vault"); }
        else if (SubjectAbsent(query, evidence) is { Count: > 0 } subject)
        {
            // The question names a subject (a project, product or person) that no retrieved passage mentions: passages about other
            // subjects cannot answer it, however similar they are (Evidence Batch 001, TEST 001: OSA question, Vanguard and JARVIS passages).
            verdict = EvidenceSufficiency.Insufficient;
            reasons.Add($"{string.Join(", ", subject.Select(t => "\"" + t + "\""))} is named in the question but in no retrieved passage: passages about other subjects cannot answer it");
        }
        else if (coverage < 0.5) { verdict = EvidenceSufficiency.Insufficient; reasons.Add($"only {covered.Count} of {terms.Count} parts of the question are addressed"); }
        else if (conflicts.Count > 0) { verdict = EvidenceSufficiency.Conflicting; reasons.Add($"{conflicts.Count} conflict(s) between passages"); }
        else
        {
            var direct = items.Where(i => i.Relevance >= 0.6 && i.Status is not (nameof(EvidenceStatus.Disputed) or nameof(EvidenceStatus.Incorrect) or nameof(EvidenceStatus.Outdated))).ToList();
            var authoritative = direct.Where(i => i.Authority is "primary_document" or "owner_note" || i.Status is nameof(EvidenceStatus.Verified) or nameof(EvidenceStatus.Corroborated)).ToList();
            if (authoritative.Count > 0 && coverage >= 0.8) { verdict = EvidenceSufficiency.Sufficient; reasons.Add($"{authoritative.Count} direct passage(s) from documents or the owner's notes cover the question"); }
            else
            {
                verdict = EvidenceSufficiency.Partial;
                if (coverage < 0.8) reasons.Add($"{missing.Count} part(s) of the question not addressed: {string.Join(", ", missing)}");
                if (authoritative.Count == 0) reasons.Add(direct.Count == 0 ? "no single passage addresses the question directly" : "direct support comes only from conversations, generated notes or copies");
            }
        }
        if (verdict != EvidenceSufficiency.Sufficient && missing.Count > 0)
            reasons.Add("evidence needed: a source that states " + string.Join(", ", missing));
        if (possible.Count > 0) reasons.Add($"{possible.Count} possible conflict(s) to check (see possible_conflicts)");
        return new(verdict, Math.Round(coverage, 2), missing, conflicts, reasons, items) { PossibleConflicts = possible };
    }

    /// <summary>Names of the question (capitalised subjects, acronyms, identifiers) that occur in no evidence passage.</summary>
    public static List<string> SubjectAbsent(string query, IReadOnlyList<RetrievedChunk> evidence)
    {
        var hay = string.Join(" ", evidence.Select(c => c.Text + " " + c.Title + " " + c.SourceUri));
        return ClaimGate.KeyEntities(query).Where(e => !e.Any(char.IsDigit) && !hay.Contains(e, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static (string Name, double Weight) Authority(RetrievedChunk c)
    {
        if (RetrievalQuality.IsBackupPath(c.SourceUri)) return ("copy", 0.3);
        return c.Kind switch
        {
            SourceKind.Document or SourceKind.Image => ("primary_document", 1.0),
            SourceKind.VaultNote => ("owner_note", 0.8),
            SourceKind.GeneratedNote => ("generated_note", 0.4),
            SourceKind.ConversationTurn when c.SourceUri.EndsWith(":assistant", StringComparison.Ordinal) => ("ai_conversation", 0.2),
            SourceKind.ConversationTurn => ("conversation", 0.4),
            _ => ("other", 0.5)
        };
    }

    private static double StatusWeight(EvidenceStatus s) => s switch
    {
        EvidenceStatus.Verified or EvidenceStatus.Corroborated => 1.0,
        EvidenceStatus.Unverified => 0.6,
        EvidenceStatus.Opinion => 0.4,
        EvidenceStatus.Disputed => 0.3,
        _ => 0.1
    };

    /// <summary>What kind of statement a passage mostly makes (cue words; a label for the reader, not a verdict).</summary>
    public static IReadOnlyList<string> Classify(RetrievedChunk c)
    {
        var labels = new List<string>
        {
            c.Status switch
            {
                EvidenceStatus.Verified => "verified_fact", EvidenceStatus.Corroborated => "corroborated", EvidenceStatus.Disputed => "disputed",
                EvidenceStatus.Opinion => "opinion", EvidenceStatus.Outdated or EvidenceStatus.Incorrect => "historical", _ => "unverified_claim"
            }
        };
        var t = c.Text;
        if (DecisionCue().IsMatch(t)) labels.Add("decision");
        if (RecommendationCue().IsMatch(t)) labels.Add("recommendation");
        if (OpinionCue().IsMatch(t) && !labels.Contains("opinion")) labels.Add("opinion");
        if (InferenceCue().IsMatch(t)) labels.Add("inference");
        return labels;
    }

    private static string Freshness(RetrievedChunk c, SourceInfo? info, DateTimeOffset now)
    {
        if (c.Status is EvidenceStatus.Outdated) return "outdated (marked)";
        var raw = info?.Modified ?? info?.Ingested;
        if (raw is null || !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return "unknown";
        var age = now - d;
        return age.TotalDays <= 90 ? "recent" : age.TotalDays <= 730 ? "older" : "historical";
    }

    [GeneratedRegex(@"\b(decided|decision|approved|agreed|we will|chose|selected)\b", RegexOptions.IgnoreCase)] private static partial Regex DecisionCue();
    [GeneratedRegex(@"\b(should|recommend(ed|ation)?|suggest(ed|ion)?|consider|best practice)\b", RegexOptions.IgnoreCase)] private static partial Regex RecommendationCue();
    [GeneratedRegex(@"\b(i think|i believe|in my opinion|i feel|seems|probably|maybe|perhaps)\b", RegexOptions.IgnoreCase)] private static partial Regex OpinionCue();
    [GeneratedRegex(@"\b(therefore|thus|hence|this means|implies|likely)\b", RegexOptions.IgnoreCase)] private static partial Regex InferenceCue();
}
