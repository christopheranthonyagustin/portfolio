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
    double Overlap, IReadOnlyList<string> Citations, IReadOnlyList<string> Issues)
{
    /// <summary>A second passage the claim rests on: another part of the same document (multi-passage support) or an
    /// independent source that corroborates a claim whose best passage is weak (Disputed, Outdated, a chat). Release 1.6.1.</summary>
    public long? SecondChunkId { get; init; }
    /// <summary>True when SecondChunkId is an independent, not weak source that states the same claim.</summary>
    public bool Corroborated { get; init; }
}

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
        // Passage text with equivalent terminology appended (RRF / Reciprocal Rank Fusion, BM25 / lexical / keyword, ...),
        // computed once per passage: a claim is not unsupported because its source uses the equivalent term.
        var expanded = evidence.ToDictionary(c => c, c => Equivalents.Expand(Fingerprints.Normalize(c.Text + " " + c.Title + " " + PathWords(c.SourceUri))));
        foreach (var raw in Sentences(answer))
        {
          var refs = CitationRefs(raw, evidence, out var fabricatedAll);
          var whole = Citation().Replace(raw, " ").Trim();
          // Release 1.6.1: a compound sentence is several claims ("X; Y", "X, and Y", "X: Y"); each is checked on its own
          // and may rest on a different passage. A fabricated citation is reported once, on the first clause.
          var first = true;
          foreach (var sentence in Clauses(whole))
          {
            var fabricated = first ? fabricatedAll : [];
            first = false;
            var type = TypeOf(sentence);
            var terms = ClaimTerms(sentence);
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
            var bestCompound = false;
            foreach (var c in evidence)
            {
                // Each passage sentence, and each clause of a compound one ("X is not Y: a 95% score does not mean Z"): a clause
                // is compared on its own, so the negation of another clause does not read as the opposite polarity. A compound
                // sentence as a whole may support a claim but is not used to contradict one (release 1.6.1).
                // Two or three consecutive sentences of the same passage may state a claim between them ("The response carries
                // diagnostics. They expose the execution mode ..."): such a window may support a claim, never contradict one.
                var sents = Sentences(c.Text).DefaultIfEmpty(c.Text).ToList();
                var windows = Enumerable.Range(0, sents.Count).SelectMany(i => new[] { 2, 3 }.Where(w => i + w <= sents.Count).Select(w => (string.Join(" ", sents.Skip(i).Take(w)), true)));
                foreach (var (s, compound) in sents.SelectMany(x => Clauses(x) is { Count: > 1 } cl ? cl.Select(y => (y, false)).Append((x, true)) : [(x, false)]).Concat(windows))
                {
                    var norm = Equivalents.Expand(Fingerprints.Normalize(s + " " + c.Title + " " + PathWords(c.SourceUri)));
                    var overlap = (double)terms.Count(t => QueryNormalizer.Contains(norm, t)) / terms.Count;
                    if (overlap == 0) continue;
                    var sNums = Numbers(s);
                    var numbersOk = numbers.All(x => sNums.Contains(x) || NumberIn(c.Text, x));
                    // A conditional or table-row statement ("| Ollama / bge-m3 | No embeddings", "if Qdrant is down ...") describes a case, not the opposite fact.
                    // The same address written apart (127.0.0.1 ... port 47821) counts as the same value (NumberIn), so it is
                    // not a figure conflict (release 1.6.1, S16).
                    var contradicts = overlap >= 0.5 && ((numbers.Count > 0 && !numbersOk && sNums.Count > 0)
                        // Opposite polarity: a word the claim negates is stated plainly by the passage, or the reverse
                        // ("does not report it" against "reports it"; "means 95% likely" against "does not mean ... 95% likely").
                        // A passage about a condition ("if Qdrant is down", a degraded-mode table) is exempt only when the claim
                        // is not about that condition itself (release 1.6.1; replaces counting negation words).
                        || (overlap >= 0.6 && PolarityFlip(sentence, s) && !(Conditional().IsMatch(s) && !Conditional().IsMatch(sentence)))
                        || (!Conditional().IsMatch(s) && Opposed(sentence, s)));
                    if (contradicts && compound) continue;
                    if (contradicts) { if (contra is null || overlap > contra.Value.Overlap) contra = (c, overlap, s.Trim(), numbersOk, true); continue; }
                    // A weak source (Disputed, Outdated, a chat) ranks below an equally good original one.
                    var score = overlap + (numbersOk ? 0.1 : 0) - (ClaimGate.WeakSource(c) is null ? 0 : 0.05);
                    if (best is null || score > best.Value.Overlap + (best.Value.NumbersOk ? 0.1 : 0) - (ClaimGate.WeakSource(best.Value.Chunk) is null ? 0 : 0.05))
                    { best = (c, overlap, s.Trim(), numbersOk, false); bestCompound = compound; }
                }
            }
            var claimIssues = new List<string>();
            ClaimStatus status;
            long? second = null;
            var corroborated = false;
            // Multi-passage support (release 1.6.1, A04): no single passage states the whole claim, but two passages of the same
            // document do between them. Both must be about the claim (each states at least a third of it), together state
            // three quarters of it, every figure and every named subject. The claim is SUPPORTED, never VERIFIED.
            if (!(best is { } b0 && b0.Overlap >= 0.75 && b0.NumbersOk) && (contra is null || contra.Value.Overlap < 0.7))
            {
                var cover = evidence.Select(c => (c, hit: terms.Select(t => QueryNormalizer.Contains(expanded[c], t)).ToArray()))
                    .Where(x => x.hit.Count(h => h) * 2 >= terms.Count).ToList();
                var entities = ClaimGate.KeyEntities(sentence);
                // Only a claim about a named subject (and not a negated one) is assembled from two passages: without a
                // subject both must name, two passages of a long document share enough ordinary words to "support" anything.
                if (entities.Count == 0 || negated > 0) cover.Clear();
                foreach (var a in cover)
                {
                    foreach (var o in cover)
                    {
                        if (o.c.ChunkId == a.c.ChunkId || o.c.SourceUri != a.c.SourceUri) continue;
                        var union = terms.Where((_, i) => a.hit[i] || o.hit[i]).Count();
                        if (union * 4 < terms.Count * 3 || union <= a.hit.Count(h => h)) continue;
                        var both = a.c.Text + " " + o.c.Text + " " + a.c.Title;
                        if (!numbers.All(x => NumberIn(both, x))) continue;
                        var hay = Equivalents.Expand(Fingerprints.Normalize(both + " " + a.c.SourceUri));
                        if (!entities.All(e => hay.Contains(Fingerprints.Normalize(e), StringComparison.Ordinal) || NumberIn(both, e))) continue;
                        best = (a.c, (double)union / terms.Count, Clip(a.c.Text) + " … " + Clip(o.c.Text), true, false);
                        second = o.c.ChunkId;
                        break;
                    }
                    if (second is not null) break;
                }
            }
            var supported = best is { } bs && bs.Overlap >= 0.75 && bs.NumbersOk;
            // A window or compound sentence never outweighs one of its own sentences that states the opposite.
            if (contra is { } ct && (!supported || ct.Overlap > best!.Value.Overlap + 0.15 || (bestCompound && ct.Chunk.ChunkId == best.Value.Chunk.ChunkId && ct.Overlap >= 0.6)))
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
                if (second is { } sc) claimIssues.Add($"supported by two passages of the same document (chunk:{b.Chunk.ChunkId} and chunk:{sc})");
                if (contra is { } other) claimIssues.Add($"another passage states otherwise (chunk:{other.Chunk.ChunkId}): disclose it");
                if (!b.NumbersOk && numbers.Count > 0) claimIssues.Add("figure or date not found in the source: " + string.Join(", ", numbers.Where(x => !NumberIn(b.Chunk.Text, x))));
                // A weak best passage (Disputed, Outdated, a chat, a generated note) is not the same as no support: an
                // independent original source that states the claim corroborates it (release 1.6.1, S04/S18). The weak status
                // stays visible in the issue; a claim with no corroboration keeps the old "supported only by" issue.
                if (status is ClaimStatus.Supported or ClaimStatus.PartiallySupported && ClaimGate.WeakSource(b.Chunk) is { } weak)
                {
                    var entities = ClaimGate.KeyEntities(sentence);
                    var corr = evidence.Where(c => c.SourceUri != b.Chunk.SourceUri && ClaimGate.WeakSource(c) is null)
                        .Select(c => (c, ov: (double)terms.Count(t => QueryNormalizer.Contains(expanded[c], t)) / terms.Count))
                        .Where(x => x.ov >= 0.75 && numbers.All(n2 => NumberIn(x.c.Text, n2)) && (negated == 0) == (Negated(x.c.Text) == 0 || Conditional().IsMatch(x.c.Text))
                                    && entities.All(e => expanded[x.c].Contains(Fingerprints.Normalize(e), StringComparison.Ordinal) || NumberIn(x.c.Text, e))
                                    && !(StatesAbsence(x.c.Text) && negated == 0 && !StatesAbsence(sentence)))
                        .OrderByDescending(x => x.ov).FirstOrDefault();
                    if (corr.c is not null)
                    {
                        second ??= corr.c.ChunkId; corroborated = true;
                        claimIssues.Add($"best passage is {weak}; corroborated by an independent source (chunk:{corr.c.ChunkId})");
                    }
                    else if (b.Chunk.Status is EvidenceStatus.Disputed or EvidenceStatus.Outdated or EvidenceStatus.Incorrect)
                        claimIssues.Add($"supported only by a source marked {b.Chunk.Status}");
                    else if (status == ClaimStatus.Supported && EvidenceAssessor.Authority(b.Chunk).Name is "ai_conversation" or "generated_note")
                        claimIssues.Add("supported only by an AI conversation or generated note, not by an original source");
                }
                // The passage says the thing is absent ("| Pinecone | ... | Not present |", "no longer used") and the claim,
                // which is not negated, says it is there: that is a contradiction, not support (release 1.6.1, S18).
                if (status is ClaimStatus.Verified or ClaimStatus.Supported && negated == 0 && second is null
                    && StatesAbsence(b.Quote) && !StatesAbsence(sentence))
                {
                    status = ClaimStatus.Contradicted;
                    claimIssues.Add("the source states it is absent or no longer used");
                }
                if (status == ClaimStatus.PartiallySupported) claimIssues.Add("parts of this sentence go beyond the source");
                // Roadmap 1.3/1.4: a claim about a named subject (a project, product, person or identifier) is supported only by a
                // passage that names it. Evidence Batch 001, TEST 001: an OSA answer "supported" by a Vanguard consent PDF and a
                // JARVIS report shared enough ordinary words to pass.
                if (status is ClaimStatus.Verified or ClaimStatus.Supported or ClaimStatus.PartiallySupported)
                {
                    var raw2 = b.Chunk.Text + " " + b.Chunk.Title + " " + b.Chunk.SourceUri + " " + (second is { } s2 ? evidence.First(e => e.ChunkId == s2).Text : "");
                    var hay = Equivalents.Expand(Fingerprints.Normalize(raw2));
                    var absentNames = ClaimGate.KeyEntities(sentence).Where(e => !hay.Contains(Fingerprints.Normalize(e), StringComparison.Ordinal) && !NumberIn(raw2, e)).ToList();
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
                refs.Select(r => "chunk:" + r).Concat(fabricated).ToList(), claimIssues) { SecondChunkId = second, Corroborated = corroborated });
          }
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
        else if (unsupported > 0)
        {
            // An unsupported addition is not qualified away: the answer is regenerated without it (release 1.6.1, A04). A
            // missing optional detail is not an unsupported claim; only what the answer states is checked.
            outcome = AuditOutcome.RejectAndRegenerate;
            issues.Add($"{unsupported} claim(s) unsupported: remove them ({string.Join(", ", material.Where(c => c.Status == ClaimStatus.Unsupported).Select(c => c.Id))})");
        }
        else if (material.Any(c => c.Issues.Count > 0) || report.Sufficiency is not EvidenceSufficiency.Sufficient)
        {
            outcome = AuditOutcome.AcceptWithQualification;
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

    internal static int Negated(string s) => Negation().Matches(s).Count;

    /// <summary>The text says something is absent, unused or gone ("Not present", "no longer used", a "| No |" table cell).</summary>
    public static bool StatesAbsence(string? s) => s is not null && Absence().IsMatch(s);

    // Verbs that carry no subject matter: "X provides GPS tracking" is supported by "GPS tracking" (release 1.6.1).
    private static readonly HashSet<string> LightVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "use", "uses", "used", "using", "provide", "provides", "provided", "offer", "offers", "support", "supports", "supported",
        "include", "includes", "included", "enable", "enables", "allow", "allows", "has", "have", "its", "their", "does", "do"
    };

    private static List<QueryTerm> ClaimTerms(string s) => Terms(s).Where(t => !LightVerbs.Contains(t.Text)).ToList();

    /// <summary>Independently checkable parts of a sentence: "X; Y", "X, and Y", "X, but Y", "X: Y". A part with fewer
    /// than two content words stays with the part before it.</summary>
    internal static List<string> Clauses(string sentence)
    {
        var parts = new List<string>();
        foreach (var p in ClauseSplit().Split(sentence))
        {
            var t = p.Trim().TrimEnd(',', ';', ':').Trim();
            if (t.Length == 0) continue;
            if (parts.Count > 0 && (ClaimTerms(t).Count < 2 || ClaimTerms(parts[^1]).Count < 2)) parts[^1] = parts[^1] + " " + t;
            else parts.Add(t);
        }
        return parts.Count == 0 ? [sentence] : parts;
    }

    private static bool NumberIn(string text, string number)
    {
        if (text.Contains(number, StringComparison.OrdinalIgnoreCase) || Fingerprints.Normalize(text).Contains(Fingerprints.Normalize(number), StringComparison.Ordinal)) return true;
        // Equivalent representations of a local address: 127.0.0.1:47821 = localhost:47821 (release 1.6.1, S16).
        // A host and port stated apart ("127.0.0.1 ... (loopback receiver, port 47821)") are the same value too.
        var m = HostPort().Match(number);
        if (!m.Success) return false;
        var port = m.Groups["p"].Value;
        var hostOk = text.Contains(m.Groups["h"].Value, StringComparison.OrdinalIgnoreCase)
                     || (m.Groups["h"].Value is "127.0.0.1" or "localhost" && (text.Contains("127.0.0.1", StringComparison.Ordinal) || text.Contains("localhost", StringComparison.OrdinalIgnoreCase) || text.Contains("loopback", StringComparison.OrdinalIgnoreCase)));
        return hostOk && Regex.IsMatch(text, @"(?<![\d.])" + port + @"(?![\d])");
    }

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

    // Markdown emphasis is removed and a bullet that follows a sentence end starts a new sentence, also when an excerpt's
    // line breaks were collapsed ("... vector database. - **Hybrid retrieval.** ...").
    private static IEnumerable<string> Sentences(string text) =>
        SentenceSplit().Split(InlineBullet().Replace(Emphasis().Replace(text ?? "", ""), "\n")).Select(x => ListPrefix().Replace(x, "").Trim()).Where(x => x.Length > 0);

    private static readonly HashSet<string> NegationSkip = new(StringComparer.Ordinal)
    {
        "be", "been", "being", "a", "an", "the", "any", "always", "actually", "really", "yet", "currently", "only", "just", "to", "it", "is", "are", "was", "were", "do", "does", "did", "have", "has", "had", "more", "longer", "quietly"
    };

    /// <summary>The subject-matter words the text negates: "does not report it" gives "report"; "uses no Pinecone" gives "pinecone".</summary>
    private static List<string> NegatedHeads(string text)
    {
        var words = WordToken().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        var heads = new List<string>();
        for (var i = 0; i < words.Count; i++)
        {
            if (!NegationWord(words[i])) continue;
            // "no other vector database", "not only X": not a negation of what follows.
            if (i + 1 < words.Count && words[i + 1] is "other" or "only" or "matter" or "doubt") continue;
            for (var j = i + 1; j < Math.Min(words.Count, i + 5); j++)
            {
                if (NegationSkip.Contains(words[j]) || LightVerbs.Contains(words[j]) || words[j].Length < 3) continue;
                heads.Add(words[j]);
                break;
            }
        }
        return heads;
    }

    private static bool NegationWord(string w) => w is "not" or "no" or "never" or "none" or "cannot" or "without" || w.EndsWith("n't", StringComparison.Ordinal);

    /// <summary>A word one text negates appears in the other with no negation in the three words before it.</summary>
    /// <summary>Conditional or table text ("if Qdrant is down ...", "| Pinecone | Not present |").</summary>
    internal static bool IsConditional(string text) => Conditional().IsMatch(text);

    internal static bool PolarityFlip(string claim, string passage) => Flip(claim, passage) || Flip(passage, claim);

    private static bool Flip(string a, string b)
    {
        var bw = WordToken().Matches(b.ToLowerInvariant()).Select(m => m.Value).ToList();
        foreach (var head in NegatedHeads(a))
        {
            var stem = head.Length > 5 ? head[..5] : head;
            for (var i = 0; i < bw.Count; i++)
                if (bw[i].StartsWith(stem, StringComparison.Ordinal) && !bw.Skip(Math.Max(0, i - 3)).Take(Math.Min(3, i)).Any(NegationWord))
                    return true;
        }
        return false;
    }

    /// <summary>The words of a source path ("file:projects/mindora/docs/personal/architecture.md" names Mindora).</summary>
    private static string PathWords(string? uri) => uri is null ? "" : Regex.Replace(uri, @"^[a-z]+:|[/_\-.]", " ");

    private static string Clip(string s) => s.Length <= 240 ? s : s[..237] + "...";

    [GeneratedRegex(@"\[(?:chunk:(?<chunk>\d+)|(?<n>\d+))\]")] private static partial Regex Citation();
    [GeneratedRegex(@"(?<![\p{L}\d])\d[\d,]*(?:[./:\-]\d+)*%?")] private static partial Regex Number();
    [GeneratedRegex(@"\b(not|no|never|none|cannot|can't|isn't|aren't|wasn't|weren't|doesn't|don't|didn't|won't|without)\b", RegexOptions.IgnoreCase)] private static partial Regex Negation();
    [GeneratedRegex(@"(\||\b(if|when|unless|whenever|missing|unavailable|down|fails?|degraded|fallback|falls back|without it)\b)", RegexOptions.IgnoreCase)] private static partial Regex Conditional();
    // No split after common abbreviations ("St. Luke's", "e.g. Qdrant"): the name would become a claim of its own.
    [GeneratedRegex(@"(?<!\b(?:St|Dr|Mr|Mrs|Ms|Jr|Sr|Inc|Ltd|Co|vs|etc|e\.g|i\.e|Fig|approx))(?<=[.!?])\s+|\n+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"\*\*|__")] private static partial Regex Emphasis();
    [GeneratedRegex(@"(?<=[.!?:)\]`])\s+[-*•]\s+(?=\S)")] private static partial Regex InlineBullet();
    [GeneratedRegex(@"[\p{L}\p{N}']+")] private static partial Regex WordToken();
    [GeneratedRegex(@"^(?<h>\d{1,3}(?:\.\d{1,3}){3}|localhost):(?<p>\d{2,5})$", RegexOptions.IgnoreCase)] private static partial Regex HostPort();
    [GeneratedRegex(@";\s+|,\s+(?=(?:and|but|while|whereas)\s)|(?<=\w)\s*:\s+(?=\p{L})")] private static partial Regex ClauseSplit();
    [GeneratedRegex(@"\b(not present|not used|no longer used|not installed|not implemented|not enabled|absent|no longer|removed|deprecated)\b|\|\s*no\s*\|", RegexOptions.IgnoreCase)] private static partial Regex Absence();
    [GeneratedRegex(@"^\s*(\d+[.)]|[-*•])\s+")] private static partial Regex ListPrefix();
    [GeneratedRegex(@"\b(i think|i believe|in my opinion|i feel)\b", RegexOptions.IgnoreCase)] private static partial Regex OpinionCue();
    [GeneratedRegex(@"\b(therefore|thus|hence|this means|which means|implies|so you|as a result)\b", RegexOptions.IgnoreCase)] private static partial Regex InferenceCue();
    [GeneratedRegex(@"\b(should|recommend|suggest|consider)\b", RegexOptions.IgnoreCase)] private static partial Regex RecommendationCue();
    [GeneratedRegex(@"\b(decided|approved|agreed|chose|selected)\b", RegexOptions.IgnoreCase)] private static partial Regex DecisionCue();
}
