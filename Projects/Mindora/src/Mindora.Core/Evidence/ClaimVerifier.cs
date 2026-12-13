using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;

namespace Mindora.Core.Evidence;

/// <summary>
/// VERIFIED: every term and figure of the claim is in one passage of a Verified/Corroborated source.
/// SUPPORTED: most terms (≥ 0.75) and every figure are in one passage. PARTIALLY_SUPPORTED: some terms (≥ 0.35).
/// UNSUPPORTED: no passage establishes it. CONTRADICTED: a passage about the same thing states a different figure or the
/// opposite polarity. NOT_CHECKED: opinions and stylistic sentences.
/// </summary>
public enum ClaimStatus { Verified, Supported, PartiallySupported, Unsupported, Contradicted, NotChecked }

public enum AuditOutcome { Accept, AcceptWithQualification, RejectAndRegenerate, Abstain }

public sealed record ClaimCheck(string Id, string Text, string Type, ClaimStatus Status, long? EvidenceChunkId, string? EvidenceQuote,
    double Overlap, IReadOnlyList<string> Citations, IReadOnlyList<string> Issues);

public sealed record AnswerAudit(AuditOutcome Outcome, IReadOnlyList<ClaimCheck> Claims, IReadOnlyList<string> Issues, EvidenceReport Evidence)
{
    public int Material => Claims.Count(c => c.Status != ClaimStatus.NotChecked);
    public int SupportedCount => Claims.Count(c => c.Status is ClaimStatus.Verified or ClaimStatus.Supported);
}

/// <summary>
/// Independent, deterministic check of a drafted answer against the evidence it was given (Evidence Intelligence,
/// 2026-12-13). The drafting model is not asked whether it was right: each sentence-level claim is compared with the
/// passages (terms, figures, dates, negation) and each citation is checked to exist and to support its sentence.
/// Lexical comparison cannot recognise paraphrases that share no words; such claims come out PARTIALLY_SUPPORTED or
/// UNSUPPORTED, which errs towards qualification rather than false confidence.
/// </summary>
public static partial class ClaimVerifier
{
    public static AnswerAudit Verify(string question, string answer, IReadOnlyList<RetrievedChunk> evidence, IReadOnlyDictionary<long, SourceInfo>? sources = null, TermRarity? rarity = null)
    {
        var report = EvidenceAssessor.Assess(question, evidence, sources, rarity: rarity);
        var claims = new List<ClaimCheck>();
        var issues = new List<string>();
        var n = 0;
        foreach (var raw in Sentences(answer))
        {
            var refs = CitationRefs(raw, evidence, out var fabricated);
            var sentence = Citation().Replace(raw, " ").Trim();
            var type = TypeOf(sentence);
            var terms = Terms(sentence);
            if (terms.Count < 2 || sentence.EndsWith('?') || type == "opinion")
            {
                if (fabricated.Count > 0) claims.Add(new($"C{++n}", sentence, type, ClaimStatus.Unsupported, null, null, 0, fabricated, [$"cites {string.Join(", ", fabricated)}, which is not among the retrieved evidence"]));
                else if (terms.Count >= 2 && type == "opinion") claims.Add(new($"C{++n}", sentence, type, ClaimStatus.NotChecked, null, null, 0, [], ["opinion: not a factual claim"]));
                continue;
            }
            var numbers = Numbers(sentence);
            var negated = Negated(sentence);
            // The best supporting passage and the best contradicting one are tracked apart: a claim that one passage states
            // and another (a degraded-mode table, an old note) negates is SUPPORTED with a disclosure, not CONTRADICTED.
            (RetrievedChunk Chunk, double Overlap, string Quote, bool NumbersOk, bool Contradicts)? best = null, contra = null;
            foreach (var c in evidence)
            {
                foreach (var s in Sentences(c.Text).DefaultIfEmpty(c.Text))
                {
                    var norm = Fingerprints.Normalize(s + " " + c.Title);
                    var overlap = (double)terms.Count(t => QueryNormalizer.Contains(norm, t)) / terms.Count;
                    if (overlap == 0) continue;
                    var sNums = Numbers(s);
                    var numbersOk = numbers.All(x => sNums.Contains(x) || NumberIn(c.Text, x));
                    // A conditional or table-row statement ("| Ollama / bge-m3 | No embeddings", "if Qdrant is down ...") describes a case, not the opposite fact.
                    var contradicts = overlap >= 0.5 && ((numbers.Count > 0 && !numbersOk && sNums.Count > 0) || (overlap >= 0.7 && Negated(s) != negated && !Conditional().IsMatch(s)) || (!Conditional().IsMatch(s) && Opposed(sentence, s)));
                    if (contradicts) { if (contra is null || overlap > contra.Value.Overlap) contra = (c, overlap, s.Trim(), numbersOk, true); continue; }
                    var score = overlap + (numbersOk ? 0.1 : 0);
                    if (best is null || score > best.Value.Overlap + (best.Value.NumbersOk ? 0.1 : 0))
                        best = (c, overlap, s.Trim(), numbersOk, false);
                }
            }
            var claimIssues = new List<string>();
            ClaimStatus status;
            var supported = best is { } bs && bs.Overlap >= 0.75 && bs.NumbersOk;
            if (contra is { } ct && (!supported || ct.Overlap > best!.Value.Overlap + 0.15))
            {
                best = ct;
                status = ClaimStatus.Contradicted;
                claimIssues.Add(numbers.Count > 0 && !ct.NumbersOk ? "a figure or date differs from the source" : "the source states the opposite");
            }
            else if (best is null) status = ClaimStatus.Unsupported;
            else
            {
                var b = best.Value;
                status = b.Overlap >= 0.8 && b.NumbersOk && b.Chunk.Status is EvidenceStatus.Verified or EvidenceStatus.Corroborated ? ClaimStatus.Verified
                    : numbers.Count > 0 && !b.NumbersOk ? ClaimStatus.Unsupported
                    : b.Overlap >= 0.75 && b.NumbersOk ? ClaimStatus.Supported
                    : b.Overlap >= 0.35 ? ClaimStatus.PartiallySupported
                    : ClaimStatus.Unsupported;
                if (contra is { } other) claimIssues.Add($"another passage states otherwise (chunk:{other.Chunk.ChunkId}): disclose it");
                if (!b.NumbersOk && numbers.Count > 0) claimIssues.Add("figure or date not found in the source: " + string.Join(", ", numbers.Where(x => !NumberIn(b.Chunk.Text, x))));
                if (status is ClaimStatus.Supported or ClaimStatus.PartiallySupported && b.Chunk.Status is EvidenceStatus.Disputed or EvidenceStatus.Outdated or EvidenceStatus.Incorrect)
                    claimIssues.Add($"supported only by a source marked {b.Chunk.Status}");
                else if (status == ClaimStatus.Supported && EvidenceAssessor.Authority(b.Chunk).Name is "ai_conversation" or "generated_note")
                    claimIssues.Add("supported only by an AI conversation or generated note, not by an original source");
                if (status == ClaimStatus.PartiallySupported) claimIssues.Add("parts of this sentence go beyond the source");
                // Roadmap 1.3/1.4: a claim about a named subject (a project, product, person or identifier) is supported only by a
                // passage that names it. Evidence Batch 001, TEST 001: an OSA answer "supported" by a Vanguard consent PDF and a
                // JARVIS report shared enough ordinary words to pass.
                if (status is ClaimStatus.Verified or ClaimStatus.Supported or ClaimStatus.PartiallySupported)
                {
                    var hay = b.Chunk.Text + " " + b.Chunk.Title + " " + b.Chunk.SourceUri;
                    var absentNames = ClaimGate.KeyEntities(sentence).Where(e => !hay.Contains(e, StringComparison.OrdinalIgnoreCase) && !NumberIn(hay, e)).ToList();
                    if (absentNames.Count > 0)
                    {
                        status = ClaimStatus.Unsupported;
                        claimIssues.Add("names " + string.Join(", ", absentNames) + ", which its best supporting passage does not mention");
                    }
                }
            }
            if (type == "inference" && status is ClaimStatus.Unsupported or ClaimStatus.PartiallySupported) claimIssues.Add("a conclusion the evidence does not state");
            if (fabricated.Count > 0) claimIssues.Add($"cites {string.Join(", ", fabricated)}, which is not among the retrieved evidence");
            if (best is { } bb && refs.Count > 0 && !refs.Contains(bb.Chunk.ChunkId))
            {
                // The cited passage must support the sentence on its own.
                var citedOverlap = evidence.Where(e => refs.Contains(e.ChunkId)).Select(e => (double)terms.Count(t => QueryNormalizer.Contains(Fingerprints.Normalize(e.Text + " " + e.Title), t)) / terms.Count).DefaultIfEmpty(0).Max();
                if (citedOverlap < 0.35) claimIssues.Add($"the cited source does not support this sentence (best support: chunk:{bb.Chunk.ChunkId})");
            }
            claims.Add(new($"C{++n}", sentence, type, status, best?.Chunk.ChunkId, best is { } q ? Clip(q.Quote) : null, Math.Round(best?.Overlap ?? 0, 2),
                refs.Select(r => "chunk:" + r).Concat(fabricated).ToList(), claimIssues));
        }

        var material = claims.Where(c => c.Status != ClaimStatus.NotChecked).ToList();
        var fabricatedAny = claims.Any(c => c.Issues.Any(i => i.Contains("not among the retrieved evidence")));
        var contradicted = material.Count(c => c.Status == ClaimStatus.Contradicted);
        var unsupported = material.Count(c => c.Status == ClaimStatus.Unsupported);
        var notSupported = material.Count(c => c.Status is ClaimStatus.Unsupported or ClaimStatus.PartiallySupported);
        var supportedCount = material.Count(c => c.Status is ClaimStatus.Verified or ClaimStatus.Supported);
        AuditOutcome outcome;
        if (material.Count == 0 && !fabricatedAny) { outcome = report.Sufficiency is EvidenceSufficiency.NoRelevantEvidence ? AuditOutcome.Abstain : AuditOutcome.Accept; issues.Add("no factual claim to verify"); }
        else if (report.Sufficiency is EvidenceSufficiency.NoRelevantEvidence) { outcome = AuditOutcome.Abstain; issues.Add("no relevant evidence: the answer cannot be grounded"); }
        else if (contradicted > 0 || fabricatedAny) { outcome = AuditOutcome.RejectAndRegenerate; issues.Add(contradicted > 0 ? $"{contradicted} claim(s) contradicted by the evidence" : "fabricated citation(s)"); }
        else if (supportedCount == 0 || notSupported * 2 > material.Count)
        {
            // No supported claim, or most claims only partly supported or unsupported: never an acceptance (Evidence Batch 001,
            // TEST 001 was accepted with qualification with zero supported claims and insufficient evidence).
            outcome = report.Sufficiency is EvidenceSufficiency.Insufficient ? AuditOutcome.Abstain : AuditOutcome.RejectAndRegenerate;
            issues.Add($"{supportedCount} of {material.Count} claim(s) supported; {unsupported} unsupported, {notSupported - unsupported} only partly supported");
        }
        else if (unsupported > 0 || material.Any(c => c.Issues.Count > 0) || report.Sufficiency is not EvidenceSufficiency.Sufficient)
        {
            outcome = AuditOutcome.AcceptWithQualification;
            if (unsupported > 0) issues.Add($"{unsupported} claim(s) unsupported: remove or qualify them");
            if (report.Sufficiency is not EvidenceSufficiency.Sufficient) issues.Add("evidence is " + report.Sufficiency + ": " + string.Join("; ", report.Reasons));
        }
        else outcome = AuditOutcome.Accept;
        if (report.Conflicts.Count > 0 && outcome == AuditOutcome.Accept) outcome = AuditOutcome.AcceptWithQualification;
        if (report.Conflicts.Count > 0) issues.Add("disclose the conflicting evidence: " + string.Join("; ", report.Conflicts.Take(3)));
        return new(outcome, claims, issues, report);
    }

    private static List<long> CitationRefs(string sentence, IReadOnlyList<RetrievedChunk> evidence, out List<string> fabricated)
    {
        fabricated = [];
        var ids = new List<long>();
        foreach (Match m in Citation().Matches(sentence))
        {
            if (m.Groups["chunk"].Success)
            {
                var id = long.Parse(m.Groups["chunk"].Value);
                if (evidence.Any(e => e.ChunkId == id)) ids.Add(id); else fabricated.Add("chunk:" + id);
            }
            else if (int.TryParse(m.Groups["n"].Value, out var k))
            {
                if (k >= 1 && k <= evidence.Count) ids.Add(evidence[k - 1].ChunkId); else fabricated.Add($"[{k}]");
            }
        }
        return ids.Distinct().ToList();
    }

    private static List<QueryTerm> Terms(string s) => QueryNormalizer.Normalize(s).Terms.ToList();

    /// <summary>Figures and dates of a sentence, normalized ("1,200" → "1200").</summary>
    public static List<string> Numbers(string s) =>
        Number().Matches(s).Select(m => m.Value.Replace(",", "").TrimEnd('.')).Where(v => v.Length > 0 && v.Any(char.IsDigit)).Distinct().ToList();

    private static int Negated(string s) => Negation().Matches(s).Count;

    private static bool NumberIn(string text, string number) =>
        text.Contains(number, StringComparison.OrdinalIgnoreCase) || Fingerprints.Normalize(text).Contains(Fingerprints.Normalize(number), StringComparison.Ordinal);

    // State words whose opposites a source may use instead of a negation ("extraction stays off" against "extraction is enabled").
    private static readonly (string Word, string[] Opposites)[] States =
    [
        ("enabled", ["disabled", "off", "turned off"]), ("disabled", ["enabled", "turned on"]), ("approved", ["rejected", "waiting", "pending", "not approved"]),
        ("active", ["inactive", "deactivated"]), ("installed", ["not installed", "uninstalled"]), ("running", ["stopped", "not running"]),
    ];

    /// <summary>The claim states a state and the passage, about the same thing (two or more shared content words), its opposite.</summary>
    private static bool Opposed(string claim, string passage)
    {
        var c = " " + Fingerprints.Normalize(claim) + " ";
        var p = " " + Fingerprints.Normalize(passage) + " ";
        var shared = Fingerprints.Tokens(claim).Where(t => t.Length >= 4 && States.All(st => st.Word != t)).Intersect(Fingerprints.Tokens(passage)).Count();
        return shared >= 2 && States.Any(st => c.Contains(" " + st.Word + " ") && !p.Contains(" " + st.Word + " ") && st.Opposites.Any(o => p.Contains(" " + o + " ")));
    }

    private static string TypeOf(string s) =>
        OpinionCue().IsMatch(s) ? "opinion"
        : InferenceCue().IsMatch(s) ? "inference"
        : RecommendationCue().IsMatch(s) ? "recommendation"
        : DecisionCue().IsMatch(s) ? "decision"
        : Number().IsMatch(s) ? "figure_or_date" : "fact";

    private static IEnumerable<string> Sentences(string text) =>
        SentenceSplit().Split(text ?? "").Select(x => ListPrefix().Replace(x, "").Trim()).Where(x => x.Length > 0);

    private static string Clip(string s) => s.Length <= 240 ? s : s[..237] + "...";

    [GeneratedRegex(@"\[(?:chunk:(?<chunk>\d+)|(?<n>\d+))\]")] private static partial Regex Citation();
    [GeneratedRegex(@"(?<![\p{L}\d])\d[\d,]*(?:[./:\-]\d+)*%?")] private static partial Regex Number();
    [GeneratedRegex(@"\b(not|no|never|none|cannot|can't|isn't|aren't|wasn't|weren't|doesn't|don't|didn't|won't|without)\b", RegexOptions.IgnoreCase)] private static partial Regex Negation();
    [GeneratedRegex(@"(\||\b(if|when|unless|whenever|missing|unavailable|down|fails?|degraded|fallback|falls back|without it)\b)", RegexOptions.IgnoreCase)] private static partial Regex Conditional();
    [GeneratedRegex(@"(?<=[.!?])\s+|\n+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"^\s*(\d+[.)]|[-*•])\s+")] private static partial Regex ListPrefix();
    [GeneratedRegex(@"\b(i think|i believe|in my opinion|i feel)\b", RegexOptions.IgnoreCase)] private static partial Regex OpinionCue();
    [GeneratedRegex(@"\b(therefore|thus|hence|this means|which means|implies|so you|as a result)\b", RegexOptions.IgnoreCase)] private static partial Regex InferenceCue();
    [GeneratedRegex(@"\b(should|recommend|suggest|consider)\b", RegexOptions.IgnoreCase)] private static partial Regex RecommendationCue();
    [GeneratedRegex(@"\b(decided|approved|agreed|chose|selected)\b", RegexOptions.IgnoreCase)] private static partial Regex DecisionCue();
}
