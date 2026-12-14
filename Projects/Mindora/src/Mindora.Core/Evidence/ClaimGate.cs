using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Text;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Security;

namespace Mindora.Core.Evidence;

/// <summary>Outcome of the claim-by-claim answer gate.</summary>
/// <param name="Accepted">True when the returned text contains only claims the cited evidence supports.</param>
/// <param name="Text">The answer built from the supported claims, each with the citation of the passage that supports it.</param>
/// <param name="Stage">accepted | claim-contradicted | fabricated-citation | no-supported-claim | mostly-unsupported | off-question.</param>
public sealed record ClaimGateResult(bool Accepted, string Text, string Stage, string Reason, IReadOnlyList<ClaimCheck> Claims, int Kept, int Dropped);

/// <summary>
/// Claim-by-claim answer gate (roadmap 1.4). It replaces the all-or-nothing local-model verifier, which rejected answers that
/// the cited passage states word for word (1.2: "port 47821 [1]"), and the "every sentence cited" rule, which failed whole
/// answers for one uncited "No.". Each sentence of the draft is checked deterministically against the evidence
/// (<see cref="ClaimVerifier"/>: terms, figures, dates, negation, opposite states, citations), and then:
/// <list type="bullet">
/// <item>any contradicted claim or fabricated citation rejects the whole draft (the model asserted something false);</item>
/// <item>a claim is kept only when SUPPORTED/VERIFIED and every key entity it names (proper names, identifiers, figures) occurs
/// in its supporting passage, so "Mindora uses Pinecone" cannot pass on "Mindora uses Qdrant as its vector database";</item>
/// <item>PARTIALLY_SUPPORTED is never accepted: qualification language does not turn an unsupported claim into an answer;</item>
/// <item>the draft is rejected when most of its material claims are unsupported (a mostly invented draft is not trimmed into
/// an answer) or when the kept claims do not address the question's key terms;</item>
/// <item>otherwise the answer is the kept claims, re-cited to their supporting passages, with a note when claims were removed.</item>
/// </list>
/// </summary>
public static partial class ClaimGate
{
    public const string NotCoveredNote = "This answer does not cover these parts of the question: ";
    public const string RemovedNote = "Statements from the draft that the sources do not support were removed.";

    public static ClaimGateResult Decide(string question, string draft, IReadOnlyList<RetrievedChunk> context)
    {
        // The trust boundary's removal marker is not source text: "removed" in it must not read as the source negating a claim.
        context = context.Select(c => c.Text.Contains(UntrustedContent.RemovedMarker, StringComparison.Ordinal)
            ? c with { Text = c.Text.Replace(UntrustedContent.RemovedMarker, " ", StringComparison.Ordinal) } : c).ToList();
        // Small models write "[n 1]" or "[n1]" and lead with "According to the evidence, ...": normalise before checking, so
        // filler words do not count as unsupported terms.
        draft = CitationArtifact().Replace(draft ?? "", "[$1]");
        draft = Filler().Replace(draft, "");
        var audit = ClaimVerifier.Verify(question, draft, context);
        // Statements about the evidence itself ("the evidence does not say", "Insufficient evidence") are abstentions, not answers.
        // A list lead-in ("the system does the following:") introduces claims; it is not one.
        var material = audit.Claims.Where(c => c.Status != ClaimStatus.NotChecked && !MetaStatement().IsMatch(c.Text) && !c.Text.TrimEnd().EndsWith(':') && !DanglingLeadIn().IsMatch(c.Text)).ToList();
        if (material.Count == 0)
            return new(false, "", "draft-abstained", "the draft states no factual claim (it says the evidence does not answer)", audit.Claims, 0, 0);
        if (audit.Claims.Any(c => c.Issues.Any(i => i.Contains("not among the retrieved evidence"))))
            return new(false, "", "fabricated-citation", "the draft cites evidence that was not retrieved", audit.Claims, 0, material.Count);
        // A figure contradicted by an older passage is accepted only when another passage states the same figure as a change
        // ("moved from 2026-03-01 to 2026-03-15", "v2 supersedes v1"): the newer statement wins, and the claim is re-pointed to it.
        for (var i = 0; i < material.Count; i++)
            if (material[i].Status == ClaimStatus.Contradicted && Superseding(material[i], context) is { } newer)
                material[i] = material[i] with { Status = ClaimStatus.Supported, EvidenceChunkId = newer.ChunkId, Issues = [.. material[i].Issues, $"resolved by a later source (chunk:{newer.ChunkId})"] };
        if (material.FirstOrDefault(c => c.Status == ClaimStatus.Contradicted) is { } contra)
            return new(false, "", "claim-contradicted", $"contradicted by the evidence: \"{Clip(contra.Text)}\" ({string.Join("; ", contra.Issues)})", audit.Claims, 0, material.Count);
        // Opposite polarity the lexical check misses: the supporting passage negates or marks absent what the claim asserts
        // ("| Pinecone | vector database | Not present |" against "Mindora uses Pinecone").
        foreach (var c in material.Where(c => c.Status is ClaimStatus.Verified or ClaimStatus.Supported))
            if (c.EvidenceQuote is { } q && Absence().IsMatch(q) && !Absence().IsMatch(c.Text) && ClaimVerifier.Negated(c.Text) == 0)
                return new(false, "", "claim-contradicted", $"the supporting passage negates the claim: \"{Clip(c.Text)}\" vs \"{Clip(q)}\"", audit.Claims, 0, material.Count);

        var kept = new List<(ClaimCheck Claim, int Number)>();
        var dropReasons = new List<string>();
        foreach (var c in material)
        {
            if (c.Status is not (ClaimStatus.Verified or ClaimStatus.Supported) || c.EvidenceChunkId is not { } id)
            {
                dropReasons.Add($"{c.Status}: {Clip(c.Text)}");
                continue;
            }
            var index = IndexOf(context, id);
            var passage = context[index];
            var other = c.SecondChunkId is { } sid && context.Any(x => x.ChunkId == sid) ? context[IndexOf(context, sid)] : null;
            // A figure the claim denies ("not USD 10 million") is not one its source must state (remediation 2026-12-14, OR-06).
            var missing = KeyEntities(c.Text).Where(e => !c.DeniedFigures.Contains(e.Replace(",", "")) && !Mentions(passage, e) && !(other is not null && Mentions(other, e))).ToList();
            if (missing.Count > 0) { dropReasons.Add($"key term(s) {string.Join(", ", missing)} not in the supporting source: {Clip(c.Text)}"); continue; }
            if (c.Issues.Any(i => i.Contains("does not support this sentence"))) { dropReasons.Add("cited source does not support: " + Clip(c.Text)); continue; }
            // Source authority (roadmap 1.3): a claim is answered only from an original document or the owner's own note that is
            // not marked outdated, disputed, incorrect or speculative. An AI conversation, a generated note or a backup copy can
            // be cited as an excerpt but never makes a claim verified.
            // Release 1.6.1: a claim whose best passage is weak but which an independent original source also states is kept,
            // cited to that original source.
            if (WeakSource(passage) is { } weak)
            {
                if (c.Corroborated && other is not null && WeakSource(other) is null) { kept.Add((c, IndexOf(context, other.ChunkId) + 1)); continue; }
                dropReasons.Add($"supported only by {weak}: {Clip(c.Text)}"); continue;
            }
            kept.Add((c, index + 1));
        }

        var dropped = material.Count - kept.Count;
        // The first claim is the direct answer ("Yes, extraction is enabled"); trimming it away would leave supported but
        // beside-the-point sentences presented as the answer.
        if (kept.Count > 0 && kept[0].Claim.Id != material[0].Id)
            return new(false, "", "direct-answer-unsupported", "the draft's direct answer is not supported: " + Clip(material[0].Text), audit.Claims, kept.Count, dropped);
        if (kept.Count == 0)
            return new(false, "", "no-supported-claim", "no claim of the draft is supported by its evidence: " + string.Join(" | ", dropReasons.Take(3)), audit.Claims, 0, dropped);
        if (dropped > kept.Count)
            return new(false, "", "mostly-unsupported", $"{dropped} of {material.Count} claims unsupported: " + string.Join(" | ", dropReasons.Take(3)), audit.Claims, kept.Count, dropped);

        // The kept claims must be about what was asked: the question's key terms (names, identifiers, figures) and at least
        // half of its content words occur in the kept claims or their supporting passages.
        var keptText = string.Join(" ", kept.Select(k => k.Claim.Text + " " + context[k.Number - 1].Title));
        var support = string.Join(" ", kept.Select(k => context[k.Number - 1].Text));
        var qTerms = Fusion.QueryTerms(question).Where(t => t.Length >= 3 && !Answerability.IsGeneric(t) && !TaskWords.Contains(t)).Distinct().ToList();
        var normKept = Equivalents.Expand(Fingerprints.Normalize(keptText + " " + support));
        // Inflections and equivalent terms count (remediation 2026-12-14, P2): "combines" is covered by "combined", "down" by "unavailable".
        var covered = qTerms.Count == 0 ? 1.0 : (double)qTerms.Count(t => Inflection.ContainsWord(normKept, t)) / qTerms.Count;
        // A possessive ("Mindora's live health status") names the same entity (remediation 2026-12-14, P7B).
        var missingKeys = KeyEntities(question).Select(e => Regex.Replace(e, @"['\u2019]s$", "")).Where(e => !(keptText + " " + support).Contains(e, StringComparison.OrdinalIgnoreCase)).ToList();
        // A premise correction (remediation 2026-12-14, OR-06: "USD 10 million, approved by the CEO. Confirm."): the question's
        // names and figures that no retrieved passage mentions at all are the unsupported part of the premise, not a topic the
        // answer missed. They are named in the answer instead of withholding the correction.
        var premiseOnly = new List<string>();
        // A request to confirm a stated premise ("... approved by the CEO. Confirm.") is handled the same way (DeepEval OR-06).
        if (kept.Any(k => k.Claim.DeniedFigures.Count > 0) || ConfirmRequest().IsMatch(question))
        {
            premiseOnly = missingKeys.Where(e => !context.Any(c => Mentions(c, e))).ToList();
            missingKeys = missingKeys.Except(premiseOnly).ToList();
            qTerms = qTerms.Where(t => !premiseOnly.Any(p => string.Equals(p, t, StringComparison.OrdinalIgnoreCase))).ToList();
            covered = qTerms.Count == 0 ? 1.0 : (double)qTerms.Count(t => Inflection.ContainsWord(normKept, t)) / qTerms.Count;
        }
        if (AsksForFigure().IsMatch(question) && !kept.Any(k => ClaimVerifier.Numbers(k.Claim.Text).Count > 0))
            return new(false, "", "off-question", "the question asks for a date or figure and no supported claim states one", audit.Claims, kept.Count, dropped);
        // Remediation 2026-12-14 (DeepEval OR-07): "Who is the Orion security officer?" asks for an identity. Kept claims that name
        // nobody beyond the question's own names ("The Orion security officer has written approval power ...") describe the role,
        // they do not answer who holds it.
        if (AsksForIdentity().IsMatch(question))
        {
            // A person's name: two or more capitalized words, at least one of which the question does not contain.
            var qWords = Regex.Matches(question.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value).ToHashSet();
            if (!kept.Any(k => PersonName().Matches(k.Claim.Text).Any(m => m.Value.Split(' ').Any(w => !qWords.Contains(w.ToLowerInvariant())))))
                return new(false, "", "off-question", "the question asks who someone is and no supported claim names a person", audit.Claims, kept.Count, dropped);
        }
        if (covered < 0.5 || missingKeys.Count > 0)
            return new(false, "", "off-question", $"the supported claims do not address the question (coverage {covered:P0}{(missingKeys.Count > 0 ? "; missing " + string.Join(", ", missingKeys) : "")})", audit.Claims, kept.Count, dropped);

        var sb = new StringBuilder();
        ClaimCheck? previous = null;
        var previousNumber = 0;
        foreach (var (claim, number) in kept)
        {
            // A kept clause of the same sentence as the kept claim before it is rendered back into that sentence
            // ("The Orion budget is not USD 10 million, but USD 250,000 ... [1]."), not as a fragment of its own.
            if (claim.ContinuesPrevious && previous is not null && material.IndexOf(previous) == material.IndexOf(claim) - 1 && sb.Length > 0)
            {
                var clause = Regex.Replace(Regex.Replace(claim.Text, @"\s+", " ").Trim(), @"\s+([.!?,;:])", "$1").TrimEnd('.', '!', '?').TrimEnd();
                var current = sb.ToString().TrimEnd();
                var marker = " [" + previousNumber + "]";
                var cut = current.LastIndexOf(marker, StringComparison.Ordinal);
                if (cut > 0 && current.Length - cut - marker.Length <= 1)
                {
                    sb.Clear().Append(current[..cut]).Append(number == previousNumber ? "" : marker).Append(", ").Append(clause)
                      .Append(" [").Append(number).Append("]. ");
                    previous = claim; previousNumber = number;
                    continue;
                }
            }
            previous = claim; previousNumber = number;
            var sentence = Regex.Replace(claim.Text, @"\s+", " ").Trim();
            sentence = Regex.Replace(sentence, @"\s+([.!?,;:])", "$1");
            // A clause split from a compound sentence ("..., and drivers acknowledge ...") starts as a sentence of its own.
            sentence = Regex.Replace(sentence, @"^(and|but|while|whereas)\s+", "", RegexOptions.IgnoreCase);
            if (sentence.Length > 0 && char.IsLower(sentence[0])) sentence = char.ToUpperInvariant(sentence[0]) + sentence[1..];
            var punct = sentence.Length > 0 && ".!?".Contains(sentence[^1]) ? sentence[^1] : '.';
            sb.Append(sentence.TrimEnd('.', '!', '?').TrimEnd()).Append(" [").Append(number).Append(']').Append(punct).Append(' ');
        }
        var text = sb.ToString().Trim();
        if (premiseOnly.Count > 0) text += "\n\nNo retrieved source mentions " + string.Join(", ", premiseOnly) + ".";
        if (dropped > 0) text += "\n\n" + RemovedNote;
        // Missing information (roadmap 1.3): parts of the question that no kept claim states are named, not silently dropped
        // ("when are the maintenance windows and how often do health checks run" answered only for the windows).
        var claimText = Equivalents.Expand(Fingerprints.Normalize(string.Join(" ", kept.Select(k => k.Claim.Text + " " + context[k.Number - 1].Title))));
        var unanswered = qTerms.Where(t => !Inflection.ContainsWord(claimText, t)).ToList();
        // A two-term question ("When is the Atlas release?") answered only for its subject is not answered: the facts kept
        // are about something else (security scenario T3, 1.6.1, once a false conflict no longer withheld the answer).
        if (qTerms.Count <= 2 && unanswered.Count > 0)
            return new(false, "", "off-question", $"the supported claims do not state {string.Join(", ", unanswered)}", audit.Claims, kept.Count, dropped);
        // A restriction or exception that the supporting passage states about what was asked, and that the kept claims leave
        // out, is quoted from the passage (remediation 2026-12-14, OR-09: "All Orion employees may ..." without "Exception:
        // contractors ... never from personal devices"). The quote is the source's own sentence, never a paraphrase.
        var qNorm = Fingerprints.Normalize(question);
        foreach (var num in kept.Select(k => k.Number).Distinct().ToList())
        {
            foreach (var ps in Regex.Split(context[num - 1].Text, @"(?<=[.!?])\s+|\n+").Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                if (!ExceptionCue().IsMatch(ps) || (GateConditional().IsMatch(ps) && !GateConditional().IsMatch(question))) continue;
                var psTerms = Fusion.QueryTerms(ps).Where(t => t.Length >= 4).Distinct().ToList();
                var about = psTerms.Count(t => Inflection.ContainsWord(qNorm, t));
                var shown = Fingerprints.Normalize(text);
                var already = psTerms.Count == 0 ? 1 : (double)psTerms.Count(t => Inflection.ContainsWord(shown, t)) / psTerms.Count;
                if (about >= 2 && already < 0.75)
                {
                    // Stated, not quoted: the sentence is the cited source's own wording, so it is supported by construction, and an
                    // exception set off in quotation marks read as something the answer did not assert (DeepEval OR-09). A leading
                    // label ("Exception:") becomes part of the lead-in.
                    var label = Regex.Match(ps, @"^\s*(\p{L}+(?:\s\p{L}+)?):\s+");
                    var body = (label.Success ? ps[label.Length..] : ps).Trim().TrimEnd('.');
                    text += "\n\nThe same source also states" + (label.Success ? " this " + label.Groups[1].Value.ToLowerInvariant() : "") + ": " + body + " [" + num + "].";
                }
            }
        }
        if (unanswered.Count > 0 && qTerms.Count > 0 && unanswered.Count * 3 >= qTerms.Count)
            text += "\n\n" + NotCoveredNote + string.Join(", ", unanswered) + ".";
        return new(true, text, "accepted", dropped > 0 ? $"{kept.Count} supported claim(s) kept, {dropped} removed" : $"{kept.Count} supported claim(s)", audit.Claims, kept.Count, dropped);
    }

    /// <summary>
    /// Names, identifiers and figures a claim depends on: capitalised words that are not sentence-initial function words,
    /// tokens with digits, and identifiers with '_', '.', ':' or '-' inside. Each must appear in the supporting passage.
    /// </summary>
    public static List<string> KeyEntities(string text)
    {
        var result = new List<string>();
        foreach (Match m in Token().Matches(text ?? ""))
        {
            var t = m.Value.Trim('.', ',', ':', ';', '-', '\'', '"', '(', ')');
            if (t.Length < 3 || Common.Contains(t)) continue;
            var key = t.Any(char.IsDigit) || IdentifierInside().IsMatch(t) || (char.IsUpper(t[0]) && t.Skip(1).Any(char.IsLower) && m.Index > 0 && !SentenceStart(text!, m.Index))
                      || (t.Length >= 3 && t.All(c => char.IsUpper(c) || char.IsDigit(c)));
            if (key && !result.Contains(t, StringComparer.OrdinalIgnoreCase)) result.Add(t);
        }
        return result;
    }

    private static bool SentenceStart(string text, int index)
    {
        var i = index - 1;
        while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
        return i < 0 || ".!?:\n".Contains(text[i]);
    }

    private static bool Mentions(RetrievedChunk c, string entity)
    {
        var hay = c.Text + " " + c.Title + " " + c.Section + " " + c.SourceUri;
        if (hay.Contains(entity, StringComparison.OrdinalIgnoreCase)) return true;
        // Equivalent terminology (RRF / Reciprocal Rank Fusion, MDT / Mobile Data Terminal), release 1.6.1; "FTS5/BM25" names
        // both of its parts (remediation 2026-12-14, P1).
        if (ClaimVerifier.EntityIn(hay, Equivalents.Expand(Fingerprints.Normalize(hay)), entity)) return true;
        if (entity.Any(char.IsDigit)) return Fingerprints.Normalize(hay).Contains(Fingerprints.Normalize(entity.Replace(",", "")), StringComparison.Ordinal)
                                              || hay.Replace(",", "").Contains(entity.Replace(",", ""), StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static int IndexOf(IReadOnlyList<RetrievedChunk> context, long id)
    {
        for (var i = 0; i < context.Count; i++) if (context[i].ChunkId == id) return i;
        return 0;
    }

    private static string Clip(string s) => s.Length <= 120 ? s : s[..117] + "...";

    // Words that state the task, not its subject ("compare ... and explain the trade-offs").
    private static readonly HashSet<string> TaskWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "compare", "comparison", "explain", "describe", "summarize", "summarise", "summary", "trade", "offs", "tradeoffs", "difference", "differences",
        "between", "versus", "detail", "details", "overview", "please", "current", "currently", "latest", "today", "now",
        "may", "might", "must", "able", "possible", "still", "confirm", "verify", "right", "true", "correct",
    };

    // Words that are capitalised for grammar or are too generic to be a key entity.
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "The", "This", "That", "These", "Those", "There", "Yes", "No", "And", "But", "For", "With", "According", "Based", "However", "Note",
        "Evidence", "Source", "Sources", "Mindora", "January", "February", "March", "April", "May", "June", "July", "August", "September",
        "October", "November", "December", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "Sundays", "USD", "PHP",
        "AI", "API", "MCP", "PDF", "URL", "ID", "OK", "TEST", "NOTE", "FAQ", "README", "FY", "UTC",
    };

    /// <summary>Why a passage cannot by itself support a final answer, or null when it can.</summary>
    public static string? WeakSource(RetrievedChunk c)
    {
        if (c.Status is EvidenceStatus.Outdated or EvidenceStatus.Incorrect or EvidenceStatus.Disputed or EvidenceStatus.AiGeneratedSuggestion or EvidenceStatus.Hypothesis or EvidenceStatus.Opinion)
            return "a source marked " + c.Status;
        var (name, _) = EvidenceAssessor.Authority(c);
        return name switch
        {
            "ai_conversation" or "conversation" => "a captured chat conversation",
            "generated_note" => "a Mindora-generated note",
            "copy" => "a backup copy",
            _ => null
        };
    }

    private static RetrievedChunk? Superseding(ClaimCheck claim, IReadOnlyList<RetrievedChunk> context)
    {
        var numbers = ClaimVerifier.Numbers(claim.Text);
        if (numbers.Count == 0) return null;
        return context.FirstOrDefault(c => Change().IsMatch(c.Text) && numbers.All(n => c.Text.Replace(",", "").Contains(n, StringComparison.OrdinalIgnoreCase))
                                           && KeyEntities(claim.Text).All(e => Mentions(c, e)));
    }

    [GeneratedRegex(@"\[\s*n\s*(\d+)\s*\]", RegexOptions.IgnoreCase)] private static partial Regex CitationArtifact();
    [GeneratedRegex(@"\b(exception|except|unless|never|only (with|if|when|after)|but not|prohibited|forbidden|not (allowed|permitted))\b", RegexOptions.IgnoreCase)] private static partial Regex ExceptionCue();
    [GeneratedRegex(@"(\||\b(if|when|whenever|missing|unavailable|down|fails?|degraded|fallback|falls back)\b)", RegexOptions.IgnoreCase)] private static partial Regex GateConditional();
    // A lead-in whose colon was lost ("the system provides [1].", "it includes the following."): no claim of its own (1.6.1, A04).
    [GeneratedRegex(@"\b(provides|provide|includes|include|offers|supports|consists of|comprises|does|following|are|is|as follows|such as|including)\s*[.:]?\s*$", RegexOptions.IgnoreCase)] private static partial Regex DanglingLeadIn();
    // Final remediation 2026-12-14 (P3 end-to-end): "According to [2], ..." and "[1] states that ..." left "According to, ..." and
    // "States that ..." in accepted answers once the citation was moved; the orphaned attribution words are removed as filler.
    [GeneratedRegex(@"\b(according to|based on|as (stated|shown|mentioned) in) (the )?(provided |available |given )?(evidence|sources?|information|notes?)( provided)?,?\s*(it (appears|seems) that\s*)?|\bthe evidence (states|shows|indicates|suggests) that\s*|\baccording to\s*(\[\d+\]\s*)*,\s*|(?<=^|[.!?]\s+|\n)(\[\d+\]\s*)?(states|says|notes) that\s+", RegexOptions.IgnoreCase)] private static partial Regex Filler();
    [GeneratedRegex(@"\b(insufficient evidence|not (explicitly |directly )?(stated|mentioned|specified|provided|given|available)|no (information|evidence|mention|data) (about|on|of|that|in|regarding)|(evidence|sources?|information) (does|do) not|(does|do)n't (say|state|mention|provide)|cannot (answer|determine|confirm)|can't (answer|determine|confirm)|unable to (answer|determine))\b", RegexOptions.IgnoreCase)] private static partial Regex MetaStatement();
    [GeneratedRegex(@"\b(not present|not used|not installed|not implemented|not enabled|absent|no longer|removed|deprecated)\b|\|\s*no\s*\|", RegexOptions.IgnoreCase)] private static partial Regex Absence();
    [GeneratedRegex(@"\b(moved|rescheduled|postponed|changed|updated|supersedes?|superseded|replaces?|now|current|latest|revised)\b", RegexOptions.IgnoreCase)] private static partial Regex Change();
    [GeneratedRegex(@"\b\p{Lu}\p{Ll}+(?:\s+\p{Lu}[\p{Ll}'\-]+)+\b")] private static partial Regex PersonName();
    [GeneratedRegex(@"\bconfirm\b|\bis (that|this|it) (right|correct|true)\b|\bright\?\s*$", RegexOptions.IgnoreCase)] private static partial Regex ConfirmRequest();
    [GeneratedRegex(@"^\s*who\s+(is|was|are|were)\s+(the|our|your|their)\s", RegexOptions.IgnoreCase)] private static partial Regex AsksForIdentity();
    [GeneratedRegex(@"^\s*(when|how (many|much|long|often)|what (date|time|year|day|port|version|number|amount|percentage))\b|\b(how (many|much)|which (date|year|port|version))\b", RegexOptions.IgnoreCase)] private static partial Regex AsksForFigure();
    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}_.:\-/,']*[\p{L}\p{N}]|\p{N}")] private static partial Regex Token();
    [GeneratedRegex(@"[\p{L}\p{N}][_.:/][\p{L}\p{N}]|\p{Lu}[\p{L}\p{N}]*-[\p{L}\p{N}]|[\p{L}\p{N}]-\p{Lu}")] private static partial Regex IdentifierInside();
}
