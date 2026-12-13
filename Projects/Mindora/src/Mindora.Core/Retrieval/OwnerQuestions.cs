using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Retrieval;

/// <summary>What a question about the owner asks for.</summary>
[Flags]
public enum OwnerTopic { None = 0, Career = 1, Credentials = 2, Skills = 4, Education = 8, Records = 16 }

/// <summary>
/// Questions about the owner ("what is on my CV?", "which Coursera certifications do I have?") are answered by the owner's
/// own documents. Chat answers that summarize them and project design documents that talk about such questions are not
/// the record, and on the real vault they outranked the CV and the certificates (re-read of 2026-12-07). This is a ranking
/// change only: every passage stays in the list, it only moves down.
/// </summary>
public static partial class OwnerQuestions
{
    public static OwnerTopic Topics(string query)
    {
        if (!FirstPerson().IsMatch(query)) return OwnerTopic.None;
        var t = OwnerTopic.None;
        if (CareerWords().IsMatch(query)) t |= OwnerTopic.Career;
        if (CredentialWords().IsMatch(query)) t |= OwnerTopic.Credentials;
        if (SkillWords().IsMatch(query)) t |= OwnerTopic.Skills;
        if (EducationWords().IsMatch(query)) t |= OwnerTopic.Education;
        // A fact written in one of the owner's documents (a form, a letter, a contract): the document answers it, not a chat about it.
        if (RecordFactWords().IsMatch(query)) t |= OwnerTopic.Records;
        return t;
    }

    public static bool IsAboutOwner(string query) => Topics(query) != OwnerTopic.None;

    /// <summary>The question names the owner's CV, résumé or profile itself ("what is on my CV").</summary>
    public static bool NamesPersonalRecord(string query) => FirstPerson().IsMatch(query) && RecordWords().IsMatch(query);

    [GeneratedRegex(@"\b(cv|resume|résumé|curriculum vitae)\b", RegexOptions.IgnoreCase)] private static partial Regex RecordWords();

    /// <summary>The owner's own record by its path or title: a CV or profile outside project folders, or a certificate.</summary>
    public static bool IsOwnersDocument(string identityOrTitle) =>
        IsCredentialDocument(identityOrTitle) ||
        (PersonalVocabulary.LooksLikePersonalRecord(identityOrTitle) && !PersonalVocabulary.InProjectFolder(identityOrTitle) && !DesignDocument().IsMatch(identityOrTitle));

    /// <summary>A certificate, badge or transcript: a third-party record of what the owner achieved.</summary>
    public static bool IsCredentialDocument(string identityOrTitle) => CredentialDocument().IsMatch(identityOrTitle) && !DesignDocument().IsMatch(identityOrTitle);

    /// <summary>The ranking weight of a passage for a question about the owner (1 = unchanged).</summary>
    public static double Weight(RetrievedChunk c, OwnerTopic topics)
    {
        if (topics == OwnerTopic.None) return 1.0;
        var where = c.SourceUri + " " + c.Title;
        if (c.Kind == SourceKind.ConversationTurn)
            return c.SourceUri.EndsWith(":assistant", StringComparison.OrdinalIgnoreCase) || c.Status == EvidenceStatus.AiGeneratedSuggestion ? 0.55 : 0.85;
        // Mindora's own notes (records, reconciliation notes) are derived from the owner's sources: below them, never removed.
        // Without this a record note under "Records/Certifications" counted as a certificate (rehearsal of 2026-12-07).
        if (c.Kind == SourceKind.GeneratedNote || c.Status == EvidenceStatus.AiGeneratedSuggestion) return 0.9;
        if (DesignDocument().IsMatch(where)) return 0.6;
        if (PersonalVocabulary.LooksLikePersonalRecord(where) && !PersonalVocabulary.InProjectFolder(where)) return 1.3;
        if ((topics & (OwnerTopic.Credentials | OwnerTopic.Education)) != 0 && CredentialDocument().IsMatch(where)) return 1.3;
        return 1.0;
    }

    /// <summary>Applies <see cref="Weight"/> to every passage and sorts again (stable for equal scores).</summary>
    public static List<RetrievedChunk> Reorder(IReadOnlyList<RetrievedChunk> ranked, OwnerTopic topics)
    {
        if (topics == OwnerTopic.None) return ranked.ToList();
        foreach (var c in ranked) c.Score = Math.Round(c.Score * Weight(c, topics), 4);
        return ranked.Select((c, i) => (c, i)).OrderByDescending(x => x.c.Score).ThenBy(x => x.i).Select(x => x.c).ToList();
    }

    [GeneratedRegex(@"\b(i|me|my|mine|myself|i've|i'm)\b", RegexOptions.IgnoreCase)] private static partial Regex FirstPerson();
    [GeneratedRegex(@"\b(cv|resume|résumé|curriculum vitae|work experience|experience|employment|employer|job|jobs|career|worked|work history|positions?|roles?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CareerWords();
    [GeneratedRegex(@"\b(certifications?|certificates?|certified|credentials?|badges?|coursera|credly|courses?|licen[cs]es?|accreditations?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialWords();
    [GeneratedRegex(@"\b(skills?|expertise|proficien\w*|technologies|tech stack|tools I)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SkillWords();
    [GeneratedRegex(@"\b(education|degree|diploma|university|college|school|studied|graduated)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EducationWords();
    [GeneratedRegex(@"\b(forms?|application|consent|contract|letter|offer|signed|sign|salary|paid|supervisor|report(ed)? to|referees?|references?|address(es)?|resided|lived|left|leave|leaving)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RecordFactWords();
    /// <summary>Requirements, design and decision documents of a project ("MINDORA SRS 2.0", "docs/03-design/…").</summary>
    [GeneratedRegex(@"(/docs/|\bsrs\b|\bsdd\b|requirements?|design[- ]document|decision[- ](paper|register)|architecture|specification|acceptance[- ]test|implementation[- ]plan)", RegexOptions.IgnoreCase)]
    private static partial Regex DesignDocument();
    [GeneratedRegex(@"(^|[^a-z])(certifications?|certificates?|coursera|credly|udemy|edx|linkedin learning|diploma|transcript of records)([^a-z]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialDocument();
}
