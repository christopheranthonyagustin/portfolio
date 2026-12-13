namespace Mindora.Core.Model;

public enum DecisionPolarity { Approved, Rejected, Unresolved }

/// <summary>A decision statement and the exact retrieved passage it came from.</summary>
public sealed record DecisionEvidence(
    string Subject,
    string? Speaker,
    DecisionPolarity Polarity,
    string? Condition,
    DateTimeOffset? Time,
    int Sequence,
    long ChunkId,
    string SourceUri,
    string SourceTitle,
    string SupportingText,
    bool IsAmbiguous,
    bool IsConflicting,
    int? SupersedesSequence);

/// <summary>
/// Extracts explicit approval/rejection statements from retrieved evidence. Pronouns are resolved only to a single
/// explicit nearby subject; unresolved statements and conflicts retain their original text and provenance.
/// </summary>
public static class DecisionEvidenceExtractor
{
    private static readonly System.Text.RegularExpressions.Regex DecisionVerb = new(
        @"\b(approve|approves|approved|approving|reject|rejects|rejected|rejecting|decline|declines|declined|authorize|authorizes|authorized|authorizing)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TimePrefix = new(
        @"^\s*\[(?<time>\d{4}-\d{2}-\d{2}T[^\]]+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex SpeakerPrefix = new(
        @"\[(?<speaker>user|assistant|assistant-suggestion|meeting-participant|interviewer|candidate)\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex PronounSubject = new(
        @"\b(it|this|that|this suggestion|that suggestion|this proposal|that proposal)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Recommendation = new(
        @"\b(?:recommend|suggest)\s+(?:adding|building|creating|using|implementing)?\s*(?<subject>[^.!?;]+)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex ConditionMarker = new(
        @"\b(subject to|provided that|if|unless|conditional on|contingent on|after|once)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static IReadOnlyList<DecisionEvidence> Extract(IReadOnlyList<RetrievedChunk> chunks)
    {
        var decisions = new List<DecisionEvidence>();
        var sequence = 0;
        foreach (var chunk in chunks)
        {
            string? lastSubject = null;
            var ambiguousAntecedent = false;
            foreach (var rawLine in chunk.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var timeMatch = TimePrefix.Match(rawLine);
                DateTimeOffset? time = DateTimeOffset.TryParse(timeMatch.Groups["time"].Value, out var parsedTime) ? parsedTime : null;
                var speakerMatch = SpeakerPrefix.Match(rawLine);
                var speaker = speakerMatch.Success ? speakerMatch.Groups["speaker"].Value.ToLowerInvariant() : null;
                var body = SpeakerPrefix.Replace(TimePrefix.Replace(rawLine, ""), "").Trim();
                var segments = System.Text.RegularExpressions.Regex.Split(body, @"(?<=[.!?])\s+|\s+but\s+");
                foreach (var segmentValue in segments)
                {
                    var segment = segmentValue.Trim().Trim('"', '\'');
                    if (segment.Length == 0) continue;
                    var decision = DecisionVerb.Match(segment);
                    if (!decision.Success)
                    {
                        var recommendation = Recommendation.Match(segment);
                        if (recommendation.Success)
                        {
                            var candidate = CleanSubject(recommendation.Groups["subject"].Value);
                            if (candidate.Length > 0) { lastSubject = candidate; ambiguousAntecedent = false; }
                        }
                        else if (ContainsMultipleTopics(segment)) { lastSubject = null; ambiguousAntecedent = true; }
                        continue;
                    }

                    var verb = decision.Value.ToLowerInvariant();
                    var before = segment[..decision.Index];
                    var after = segment[(decision.Index + decision.Length)..];
                    var negated = System.Text.RegularExpressions.Regex.IsMatch(before, @"\b(not|never|no|n't)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                                  || System.Text.RegularExpressions.Regex.IsMatch(after, @"^\s+(?:not|never)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var condition = ExtractCondition(after);
                    var subjectText = ExtractSubject(after);
                    var isPronoun = PronounSubject.IsMatch(subjectText) || string.IsNullOrWhiteSpace(subjectText);
                    var ambiguous = false;
                    if (isPronoun)
                    {
                        if (!ambiguousAntecedent && !string.IsNullOrWhiteSpace(lastSubject)) subjectText = lastSubject;
                        else { subjectText = ""; ambiguous = true; }
                    }
                    else
                    {
                        subjectText = CleanSubject(subjectText);
                        lastSubject = subjectText.Length > 0 ? subjectText : lastSubject;
                        ambiguousAntecedent = false;
                    }

                    var polarity = ambiguous || string.IsNullOrWhiteSpace(subjectText)
                        ? DecisionPolarity.Unresolved
                        : negated || verb.StartsWith("reject", StringComparison.Ordinal) || verb.StartsWith("declin", StringComparison.Ordinal)
                            ? DecisionPolarity.Rejected
                            : DecisionPolarity.Approved;
                    var item = new DecisionEvidence(
                        string.IsNullOrWhiteSpace(subjectText) ? "Unresolved subject" : subjectText,
                        speaker, polarity, condition, time, ++sequence, chunk.ChunkId, chunk.SourceUri, chunk.Title,
                        segment, ambiguous, false, null);

                    var prior = decisions.LastOrDefault(x => NormalizeSubject(x.Subject) == NormalizeSubject(item.Subject));
                    if (prior is not null && prior.Polarity != item.Polarity && prior.Polarity != DecisionPolarity.Unresolved && item.Polarity != DecisionPolarity.Unresolved)
                    {
                        var clearRevision = prior.Speaker == item.Speaker && prior.Time is not null && item.Time is not null && item.Time > prior.Time;
                        if (clearRevision) item = item with { SupersedesSequence = prior.Sequence };
                        else
                        {
                            decisions[decisions.IndexOf(prior)] = prior with { IsConflicting = true };
                            item = item with { IsConflicting = true };
                        }
                    }
                    decisions.Add(item);
                }
            }
        }
        return decisions;
    }

    private static bool ContainsMultipleTopics(string text) =>
        text.Contains(" and ", StringComparison.OrdinalIgnoreCase) &&
        System.Text.RegularExpressions.Regex.Matches(text, @"\b(?:proposal|project|dashboard|service|system|feature|transcript)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count > 1;

    private static string ExtractCondition(string after)
    {
        var marker = ConditionMarker.Match(after);
        return marker.Success ? after[marker.Index..].Trim(' ', ',', '.', ';') : "";
    }

    private static string ExtractSubject(string after)
    {
        var value = ConditionMarker.Match(after).Success ? after[..ConditionMarker.Match(after).Index] : after;
        value = System.Text.RegularExpressions.Regex.Replace(value, @"\[[^\]]+\]|\([^\)]+\)", " ");
        value = System.Text.RegularExpressions.Regex.Replace(value, @"\b(please|now|yet|it|this|that|the|a|an|i|we|you|he|she|they|my|our|their|for|to|one|only|test|send|sending|submitting)\b", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return CleanSubject(value);
    }

    private static string CleanSubject(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value, @"[^\p{L}\p{N} -]", " ").Trim().Trim('-', ' ');

    private static string NormalizeSubject(string value) => string.Join(' ', value.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
