using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mindora.Core.Knowledge;

/// <summary>Record types of the knowledge model (one Obsidian note each, rendered in phase 3).</summary>
public static class RecordTypes
{
    public const string Profile = "profile", Employment = "employment", Skill = "skill", Learning = "learning",
        Certification = "certification", Project = "project", Activity = "activity", Achievement = "achievement",
        Topic = "topic", Artifact = "artifact",
        Organization = "organization", Person = "person", Opportunity = "opportunity", Decision = "decision", Research = "research",
        Task = "task", Document = "document", Conversation = "conversation";

    public static readonly string[] All = [Profile, Employment, Skill, Learning, Certification, Project, Activity, Achievement, Topic, Artifact,
        Organization, Person, Opportunity, Decision, Research, Task, Document, Conversation];

    /// <summary>Types that state something about the owner. Only the owner's own words (or a document) can support them.</summary>
    public static readonly string[] AboutOwner = [Profile, Employment, Skill, Certification, Project, Activity, Achievement];
}

/// <summary>What a piece of evidence shows about a skill (used by the stage rules).</summary>
public static class Signals
{
    public const string Mention = "mention", Question = "question", Structured = "structured", Practice = "practice",
        ProjectUse = "project-use", Implemented = "implemented", Published = "published", Certificate = "certificate";

    public static readonly string[] All = [Mention, Question, Structured, Practice, ProjectUse, Implemented, Published, Certificate];
}

/// <summary>Who wrote the quoted text.</summary>
public static class Speakers
{
    public const string User = "user", Assistant = "assistant", Participant = "participant", Document = "document";
}

/// <summary>A fact proposed by the extraction model. Nothing in it is trusted until <see cref="FactValidator"/> accepts it.</summary>
public sealed record CandidateFact
{
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("claim")] public string Claim { get; init; } = "";
    [JsonPropertyName("quote")] public string Quote { get; init; } = "";
    [JsonPropertyName("speaker")] public string Speaker { get; init; } = "";
    [JsonPropertyName("signal")] public string? Signal { get; init; }
    [JsonPropertyName("project")] public string? Project { get; init; }
    [JsonPropertyName("attributes")] public Dictionary<string, string>? Attributes { get; init; }
}

/// <summary>One turn of a source as the validator sees it.</summary>
public sealed record SourceTurn(int Index, string Role, string Text);

/// <summary>A candidate that passed validation, tied to the exact turn that contains its quote.</summary>
/// <param name="QuoteRecovered">The model's quote was not in the source; the quote is the source sentence that contains the name.</param>
/// <param name="Reattributed">The model named the wrong speaker; the speaker is the author of the quoted turn.</param>
public sealed record ValidatedFact(string Type, string Name, string NameKey, string Claim, string Quote, string Speaker, int TurnIndex,
    string Signal, string? Project, IReadOnlyDictionary<string, string> Attributes, bool QuoteRecovered = false, bool Reattributed = false);

public sealed record Rejection(CandidateFact Candidate, string Reason);

/// <summary>
/// Deterministic checks on model output. A candidate is accepted only when its quote occurs word for word in one turn of
/// the source (whitespace and quotation-mark style aside), the speaker it names is the author of that turn, and the record
/// name is grounded in the quote. Text written by the assistant is never evidence about the owner: a profile, job, skill,
/// certification, project, activity or achievement must be quoted from the owner's own turn. Skill signals that need
/// proof (practice, structured learning, project use) are downgraded to a mention when the turn does not show it.
/// </summary>
public static partial class FactValidator
{
    /// <param name="ownersDocument">The source is the owner's own record (a CV, a certificate, a transcript): facts it states
    /// about the owner need no first person ("Jordan Sample has successfully completed ..."). Any other document is treated
    /// like the owner's words: a fact about the owner must be stated in the first person.</param>
    public static (List<ValidatedFact> Accepted, List<Rejection> Rejected) Validate(IEnumerable<CandidateFact> candidates, IReadOnlyList<SourceTurn> turns, bool ownersDocument = false)
    {
        var accepted = new List<ValidatedFact>();
        var rejected = new List<Rejection>();
        var prepared = turns.Select(t => (Turn: t, Flat: Flatten(t.Text))).ToList();
        foreach (var c in candidates)
        {
            var reason = Check(c, prepared, ownersDocument, out var fact);
            if (fact is not null) accepted.Add(fact);
            else rejected.Add(new(c, reason!));
        }
        // The same fact quoted twice from the same turn counts once.
        var unique = accepted.GroupBy(f => (f.Type, f.NameKey, f.TurnIndex, Q: Flatten(f.Quote))).Select(g => g.First()).ToList();
        return (unique, rejected);
    }

    private static string? Check(CandidateFact c, List<(SourceTurn Turn, string Flat)> turns, bool ownersDocument, out ValidatedFact? fact)
    {
        fact = null;
        var type = (c.Type ?? "").Trim().ToLowerInvariant();
        if (!RecordTypes.All.Contains(type)) return $"unknown type '{c.Type}'";
        var name = (c.Name ?? "").Trim();
        if (name.Length is < 2 or > 120) return "name missing or too long";
        if (name.Length > 80 || name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 8) return "name is a sentence, not a record name";
        var quote = Flatten(c.Quote ?? "");
        var speaker = (c.Speaker ?? "").Trim().ToLowerInvariant();
        if (speaker is "you" or "me" or "owner" or "human") speaker = Speakers.User;
        if (speaker is "ai" or "model" or "bot" or "chatgpt" or "claude" or "gemini") speaker = Speakers.Assistant;
        if (speaker is "assistant-suggestion" or "ai-suggestion") speaker = Speakers.Assistant;
        if (speaker is "meeting-participant" or "other-speaker") speaker = Speakers.Participant;
        if (speaker is "file" or "doc" or "email" or "record") speaker = Speakers.Document;
        var hits = quote.Length is >= 8 and <= 800 ? turns.Where(t => t.Flat.Contains(quote, StringComparison.Ordinal)).ToList() : [];
        var recovered = false;
        if (hits.Count == 0)
        {
            // The model named something without copying its words exactly. The evidence is then the sentence of the source
            // that contains the name (still the source's own words), preferring the owner's messages; if no message
            // contains the name, the candidate is rejected.
            var why = quote.Length < 8 ? "quote missing or shorter than 8 characters" : quote.Length > 800 ? "quote longer than 800 characters" : "quote not found word for word in the source";
            var found = FindSentence(name, turns.Where(t => t.Turn.Role is Speakers.User or Speakers.Document))
                ?? (RecordTypes.AboutOwner.Contains(type) ? null : FindSentence(name, turns.Where(t => t.Turn.Role != Speakers.User)));
            if (found is null) return why;
            quote = found;
            hits = turns.Where(t => t.Flat.Contains(quote, StringComparison.Ordinal)).ToList();
            recovered = true;
        }
        // Attribution is read from the source, not taken from the model: the quote belongs to the turn it is in.
        var own = hits.FirstOrDefault(t => t.Turn.Role == speaker);
        if (own == default) own = hits.FirstOrDefault(t => t.Turn.Role == Speakers.User);
        if (own == default) own = hits[0];
        var turn = own.Turn;
        if (turn.Role is Speakers.Assistant or Speakers.Participant && RecordTypes.AboutOwner.Contains(type))
            return turn.Role == Speakers.Assistant ? "assistant text is not evidence about you" : "participant text is not evidence about you";
        if (type == RecordTypes.Decision && turn.Role is Speakers.Assistant or Speakers.Participant)
            return "assistant or participant text is not a confirmed decision";
        // A profile record is named by its field ("location"); its value, checked below, must be in the quote instead.
        if (type != RecordTypes.Profile && !Grounded(name, quote)) return "record name does not appear in the quote";
        // Asking for a fact is not stating it ("what is my address?"): a question supports only a skill (the owner asked about it).
        if (RecordTypes.AboutOwner.Contains(type) && type != RecordTypes.Skill && quote.TrimEnd().EndsWith('?'))
            return "a question is not a fact about you";
        // Requests to the assistant ("create me a prompt") read as activities but are not things the owner did.
        if (type == RecordTypes.Activity) return "activities are not taken from chats";
        // A job, certificate, achievement or personal fact must be stated in the first person ("I joined…", "my CV"):
        // "your details go to OpenAI" or "act as a Principal Architect" are not facts about the owner.
        if (type is RecordTypes.Employment or RecordTypes.Certification or RecordTypes.Achievement or RecordTypes.Profile && !(ownersDocument && turn.Role == Speakers.Document) && !FirstPerson().IsMatch(quote))
            return "not stated by you about yourself";
        // A profile fact needs its value ("I live in Cebu"), not only the field ("my address").
        if (type == RecordTypes.Profile && !(c.Attributes ?? []).Any(kv => kv.Key.Equals("value", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(kv.Value) && quote.Contains(Flatten(kv.Value), StringComparison.OrdinalIgnoreCase)))
            return "profile fact without its value in the quote";
        // A topic or learning subject must be something the owner raised, not only a heading in an answer.
        if (type is RecordTypes.Topic or RecordTypes.Learning && turn.Role == Speakers.Assistant
            && !turns.Any(t => t.Turn.Role == Speakers.User && Grounded(name, t.Flat)))
            return "topic only in the assistant's text";

        // A line of a checklist or outline in the owner's prompt ("- Scalability", "10. Query routing and retrieval selection.")
        // is something they ask about, not a skill they have.
        if (type == RecordTypes.Skill && turn.Role == Speakers.User && IsChecklistLine(name, quote, turn.Text))
            return "a line of a pasted list or checklist is not a skill you have";

        var signal = type == RecordTypes.Skill ? CheckSignal((c.Signal ?? "").Trim().ToLowerInvariant(), c.Project, turn) : Signals.Mention;
        var project = signal == Signals.ProjectUse ? c.Project!.Trim() : null;
        var attrs = (c.Attributes ?? []).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) && kv.Value.Length <= 200)
            .Take(12).GroupBy(kv => kv.Key.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Value.Trim());
        // A single-valued attribute (a date, an employer) must itself be in the quote, so a guessed value cannot enter a record.
        foreach (var k in attrs.Keys.ToList())
            if (!quote.Contains(Flatten(attrs[k]), StringComparison.OrdinalIgnoreCase)) attrs.Remove(k);
        fact = new(type, name, NameKey(name), (c.Claim ?? "").Trim(), quote, turn.Role, turn.Index, signal, project, attrs, recovered, speaker.Length > 0 && speaker != turn.Role);
        return null;
    }

    /// <summary>The first sentence (at most 300 characters around the name) of these turns that contains the name.</summary>
    private static string? FindSentence(string name, IEnumerable<(SourceTurn Turn, string Flat)> turns)
    {
        foreach (var (_, flat) in turns)
            foreach (var sentence in SentenceEnd().Split(flat))
            {
                if (sentence.Length < 8 || !Grounded(name, sentence)) continue;
                if (sentence.Length <= 300) return sentence.Trim();
                var word = Fingerprints(name).Split(' ').FirstOrDefault(w => w.Length >= 2) ?? name;
                var at = Math.Max(0, sentence.IndexOf(word, StringComparison.OrdinalIgnoreCase));
                var start = Math.Max(0, at - 100);
                return sentence.Substring(start, Math.Min(300, sentence.Length - start)).Trim();
            }
        return null;
    }

    /// <summary>The stage-relevant signal, kept only when the turn shows it; otherwise a mention (or a question).</summary>
    private static string CheckSignal(string signal, string? project, SourceTurn turn)
    {
        var plain = turn.Role == Speakers.User && turn.Text.TrimEnd().EndsWith('?') ? Signals.Question : Signals.Mention;
        return signal switch
        {
            Signals.Question => Signals.Question,
            Signals.Structured when StructuredWords().IsMatch(turn.Text) => Signals.Structured,
            Signals.Practice when LooksLikeOwnWork(turn.Text) => Signals.Practice,
            Signals.ProjectUse when !string.IsNullOrWhiteSpace(project) && Flatten(turn.Text).Contains(Flatten(project), StringComparison.OrdinalIgnoreCase) => Signals.ProjectUse,
            // Implemented, published and certificate need a project file, a published page or a certificate: a chat cannot show them.
            _ => plain
        };
    }

    /// <summary>
    /// True when the line that names the skill is a short heading-like item (at most 10 words, no first person, no question,
    /// not an intro ending in ':') in a list of at least three such items, the list is not introduced as the owner's own
    /// ("my skills:", "I use:"), and the name is a generic phrase. A single word, or a two-word term with an acronym, a
    /// digit or an inner capital ("Hybrid RAG", "BM25 ranking", "C# generics"), is still kept.
    /// </summary>
    public static bool IsChecklistLine(string name, string quote, string text)
    {
        if (SpecificTerm(name)) return false;
        var lines = text.Replace("\r", "").Split('\n').Select(l => Flatten(ListMarker().Replace(l, ""))).ToList();
        var q = Flatten(quote);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || !(q.Contains(line, StringComparison.Ordinal) || line.Contains(q, StringComparison.Ordinal)) || !Grounded(name, line)) continue;
            if (!HeadingItem(line)) return false;
            var near = 0;
            for (int j = i - 1, seen = 0; j >= 0 && seen < 2; j--) { if (lines[j].Length == 0) continue; seen++; if (HeadingItem(lines[j])) near++; }
            for (int j = i + 1, seen = 0; j < lines.Count && seen < 2; j++) { if (lines[j].Length == 0) continue; seen++; if (HeadingItem(lines[j])) near++; }
            if (near < 2) return false;
            // The line that introduces the list: the nearest line above that is not an item.
            for (var j = i - 1; j >= 0; j--)
            {
                if (lines[j].Length == 0 || HeadingItem(lines[j])) continue;
                return !OwnList().IsMatch(lines[j]);
            }
            return true;
        }
        return false;
    }

    private static bool HeadingItem(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return words is >= 1 and <= 10 && !line.EndsWith('?') && !line.EndsWith(':') && !FirstPerson().IsMatch(line)
            && !line.Contains('`') && !SentenceEnd().IsMatch(line.TrimEnd('.'));
    }

    private static bool SpecificTerm(string name)
    {
        var words = name.Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries);
        // One word ("Python", "Docker") is given the benefit of the doubt: a stack list is common and cannot be told from "Scalability".
        return words.Length == 1 || words.Length == 2 && words.Any(w => w.Any(ch => char.IsDigit(ch) || ch is '#' or '+') || w.Count(char.IsUpper) >= 2 || (w.Length > 1 && w.Skip(1).Any(char.IsUpper)));
    }

    private static bool LooksLikeOwnWork(string text) =>
        text.Contains("```", StringComparison.Ordinal) || CommandLine().IsMatch(text) || ErrorOutput().IsMatch(text);

    /// <summary>At least one significant word of the name (3+ letters, or a short all-caps/digit token like "C#" or "Go") is in the quote.</summary>
    public static bool Grounded(string name, string quote)
    {
        var q = " " + Fingerprints(quote) + " ";
        var words = Fingerprints(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // A word matches a quote word equal to it, or the same word with a version number ("sqlite" in "sqlite3", "python" in "python3.12").
        bool InQuote(string w) => tokens.Any(t => t == w || (t.StartsWith(w, StringComparison.Ordinal) && t.Length > w.Length && t[w.Length..].All(ch => char.IsDigit(ch) || ch == '.')));
        return words.Any(w => (w.Length >= 3 || w.Any(char.IsDigit) || name.Contains(w.ToUpperInvariant(), StringComparison.Ordinal)) && !Stop.Contains(w) && InQuote(w))
            || q.Contains(" " + Fingerprints(name) + " ", StringComparison.Ordinal);
    }

    private static readonly HashSet<string> Stop = ["the", "and", "for", "with", "using", "from", "into", "about", "your", "my"];

    /// <summary>Key used to match records by name: case, accents, punctuation and extra spacing removed ("Node.js" and "node js" match).</summary>
    public static string NameKey(string name) => Fingerprints(name);

    private static string Fingerprints(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) || ch is '#' or '+' ? char.ToLowerInvariant(ch) : ' ');
        }
        return Spaces().Replace(sb.ToString(), " ").Trim();
    }

    /// <summary>Whitespace collapsed and typographic quotes/dashes made plain, so a quote that differs only in those still matches.</summary>
    public static string Flatten(string s) =>
        Spaces().Replace(s.Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u2013', '-').Replace('\u2014', '-').Replace("\u00A0", " "), " ").Trim();

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\b(I|I'm|I've|I'd|I'll|me|my|mine|myself|we|our|us)\b", RegexOptions.IgnoreCase)] private static partial Regex FirstPerson();
    [GeneratedRegex(@"(?<=[.!?])\s+")] private static partial Regex SentenceEnd();
    [GeneratedRegex(@"^\s*(?:[-*+•]|\d{1,2}[.)]|#{1,6}|\[[ xX]\])\s+")] private static partial Regex ListMarker();
    [GeneratedRegex(@"\b(?:I|my|we|our)\b.*\b(?:skills?|know|use|used|worked|experience|stack|tools?|built|learn(?:ed|ing|t)?|certifi\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OwnList();
    [GeneratedRegex(@"\b(course|tutorial|lesson|exercise|module|chapter|bootcamp|curriculum|syllabus|assignment|homework|quiz|practice test|study plan|learning session)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StructuredWords();
    [GeneratedRegex(@"(?m)^\s*(?:\$|>|PS [A-Z]:\\[^>]*>|C:\\[^>]*>)\s*\S+|^\s*(?:dotnet|npm|npx|git|pip|python|node|docker|sqlite3|curl|ollama|kubectl|az|aws)\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex CommandLine();
    [GeneratedRegex(@"(?i)\b(exception|traceback|error\s+[A-Z]{1,4}\d{2,}|stack trace|exit code \d+)\b")]
    private static partial Regex ErrorOutput();
}

/// <summary>The eight skill stages, lowest first.</summary>
public enum SkillStage { None = 0, Discovered, Exploring, Learning, Practiced, Applied, Implemented, Demonstrated, AchievementVerified }

/// <summary>One piece of evidence as the stage rules see it.</summary>
public sealed record StageEvidence(string Speaker, string Signal, string SourceKind, string Session, string? Project);

/// <summary>
/// Deterministic skill stages. The stage is the highest one whose rule some evidence meets; the assistant's text never
/// counts. Discovered: the owner mentions or asks about it. Exploring: in two or more separate sessions. Learning: the
/// owner follows structured material. Practiced: the owner's own code, commands or results. Applied: used in a named
/// project. Implemented: a working component in a project's files (document evidence). Demonstrated: shared or published
/// work (document evidence). Achievement verified: a certificate or third-party record (document evidence).
/// </summary>
public static class StageRules
{
    public static SkillStage Compute(IEnumerable<StageEvidence> evidence)
    {
        var own = evidence.Where(e => e.Speaker is Speakers.User or Speakers.Document).ToList();
        if (own.Count == 0) return SkillStage.None;
        bool Doc(StageEvidence e) => e.Speaker == Speakers.Document && e.SourceKind == "file";
        if (own.Any(e => e.Signal == Signals.Certificate && Doc(e))) return SkillStage.AchievementVerified;
        if (own.Any(e => e.Signal == Signals.Published && Doc(e))) return SkillStage.Demonstrated;
        if (own.Any(e => e.Signal == Signals.Implemented && Doc(e))) return SkillStage.Implemented;
        if (own.Any(e => e.Signal == Signals.ProjectUse && !string.IsNullOrWhiteSpace(e.Project))) return SkillStage.Applied;
        if (own.Any(e => e.Signal == Signals.Practice)) return SkillStage.Practiced;
        if (own.Any(e => e.Signal == Signals.Structured)) return SkillStage.Learning;
        if (own.Select(e => e.Session).Distinct().Count() >= 2) return SkillStage.Exploring;
        return SkillStage.Discovered;
    }

    public static string Label(SkillStage s) => s switch
    {
        SkillStage.AchievementVerified => "Achievement verified",
        SkillStage.None => "None",
        _ => s.ToString()
    };
}

/// <summary>What a piece of new evidence did to the knowledge already recorded (one reconciliation entry each).</summary>
public static class ReconciliationKinds
{
    public const string New = "new", Additional = "additional", Correction = "correction", Obsolete = "obsolete", Conflict = "conflict",
        DuplicateCandidate = "duplicate-candidate", HistoricalUpdate = "historical-update";

    public static readonly string[] All = [New, Additional, Correction, Obsolete, Conflict, DuplicateCandidate, HistoricalUpdate];

    public static string Label(string kind) => kind switch
    {
        DuplicateCandidate => "Duplicate candidate", HistoricalUpdate => "Historical update",
        _ => char.ToUpperInvariant(kind[0]) + kind[1..]
    };
}

/// <summary>
/// How new evidence is classified against a record. Nothing here changes a record: a correction, an obsolescence and a
/// conflict all keep the recorded value and the new one side by side, and wait for review. The newer statement is never
/// assumed to be right, and evidence written by an AI assistant is never verified.
/// </summary>
public static partial class ReconciliationRules
{
    private static readonly HashSet<string> Historical = new(StringComparer.OrdinalIgnoreCase)
    { "end", "end_date", "ended", "until", "status", "expires", "expiry", "expiration", "expiration_date", "valid_until", "completed", "left", "renewed" };

    /// <summary>An attribute that records a later stage of the same thing (an end date, an expiry, a status), not a new thing.</summary>
    public static bool IsHistorical(string attribute) => Historical.Contains(attribute.Trim());

    public static bool SaysObsolete(string quote) => ObsoleteCue().IsMatch(quote);
    public static bool SaysCorrection(string quote) => CorrectionCue().IsMatch(quote);

    /// <summary>
    /// Two values that say the same thing: equal after normalization, or (for values without digits) one is the other
    /// with words left out ("Kubernetes" and "Kubernetes Fundamentals"). A date or a number must match exactly.
    /// </summary>
    public static bool SameValue(string a, string b)
    {
        var (ka, kb) = (FactValidator.NameKey(a), FactValidator.NameKey(b));
        if (ka == kb) return true;
        if (ka.Any(char.IsDigit) || kb.Any(char.IsDigit) || ka.Length == 0 || kb.Length == 0) return false;
        var (wa, wb) = (ka.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(), kb.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet());
        return wa.IsSubsetOf(wb) || wb.IsSubsetOf(wa);
    }

    /// <summary>A value that differs from the recorded one: obsolete or correction when the quote says so, otherwise a conflict.</summary>
    public static string ForChangedValue(string quote) =>
        SaysObsolete(quote) ? ReconciliationKinds.Obsolete : SaysCorrection(quote) ? ReconciliationKinds.Correction : ReconciliationKinds.Conflict;

    /// <summary>An attribute the record did not have yet.</summary>
    public static string ForAddedAttribute(string attribute, string quote) =>
        SaysObsolete(quote) ? ReconciliationKinds.Obsolete : IsHistorical(attribute) ? ReconciliationKinds.HistoricalUpdate : ReconciliationKinds.Additional;

    /// <summary>Never "verified": that is the owner's decision. Anything that disagrees with the record needs review.</summary>
    public static string Verification(string kind) =>
        kind is ReconciliationKinds.Correction or ReconciliationKinds.Obsolete or ReconciliationKinds.Conflict or ReconciliationKinds.DuplicateCandidate
            ? "needs-review" : "unverified";

    /// <summary>How much the evidence itself can be trusted: a document over the owner's words over an assistant's text.</summary>
    public static double Confidence(string speaker, bool quoteRecovered) =>
        Math.Round((speaker switch { Speakers.Document => 0.8, Speakers.User => 0.7, _ => 0.3 }) - (quoteRecovered ? 0.1 : 0), 2);

    [GeneratedRegex(@"\b(no longer|not (?:valid|current|active) any ?more|expired|obsolete|outdated|out of date|superseded|deprecated|replaced by|revoked|lapsed|discontinued|invalid(?:ated)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ObsoleteCue();
    [GeneratedRegex(@"\b(correction|corrected|to correct|actually|in fact|was wrong|is wrong|was incorrect|mistake|typo|should (?:be|read|have been)|updated? to|changed to|instead of)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CorrectionCue();
}
