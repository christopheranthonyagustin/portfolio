using System.Text.RegularExpressions;

namespace Mindora.Core.Retrieval;

/// <summary>
/// Questions about the owner's own details use everyday words that personal records do not: you ask for your
/// "birthday", a CV says "Date of Birth"; you ask where you "live" or for your "address", a CV header gives a city.
/// Without these terms neither BM25 nor a small embedding model connects the two (CV defect found 2026-12-06).
/// The list is small, fixed and covers personal-record fields only; it adds terms, it never removes the user's words.
/// </summary>
public static partial class PersonalVocabulary
{
    private static readonly (Regex Trigger, string Terms)[] Rules =
    [
        (Trigger(@"birthday|date of birth|birth\s*date|birthdate|\bdob\b|\bborn\b|how old|my age"), "date of birth born"),
        (Trigger(@"address|where (do|did) i live|where i live|my (home|residence|location)|reside|residential|hometown|based in|where am i (from|based)"), "address residence city location"),
        (Trigger(@"phone|mobile|contact number|cell"), "phone mobile contact"),
        (Trigger(@"e-?mail"), "email"),
        (Trigger(@"nationality|citizenship|citizen"), "nationality citizenship"),
        (Trigger(@"\bmarried\b|civil status|marital"), "civil status marital"),
    ];

    /// <summary>The query with any matching field terms appended, or the query unchanged.</summary>
    public static string Expand(string query)
    {
        var extra = Rules.Where(r => r.Trigger.IsMatch(query)).Select(r => r.Terms).ToList();
        return extra.Count == 0 ? query : query + " " + string.Join(' ', extra);
    }

    /// <summary>The personal-field phrases in the question, each with the record labels that answer it.</summary>
    public static IReadOnlyList<(string Phrase, string Labels)> FieldMatches(string query) =>
        Rules.SelectMany(r => r.Trigger.Matches(query).Select(m => (m.Value, r.Terms))).ToList();

    /// <summary>True when the question asks for one of the owner's own personal-record fields.</summary>
    public static bool IsPersonalField(string query) => Rules.Any(r => r.Trigger.IsMatch(query)) && FirstPerson().IsMatch(query);

    /// <summary>File names of personal records: CVs, résumés and profiles.</summary>
    public static bool LooksLikePersonalRecord(string pathOrTitle) => PersonalRecordName().IsMatch(pathOrTitle);

    /// <summary>A file in a project folder belongs to that project (a client's CV is not the owner's), except files the owner
    /// attached to a chat, which Mindora keeps under the knowledge folder's Evidence/Attachments (2026-12-08: the owner's job
    /// application form ranked below a project README).</summary>
    public static bool InProjectFolder(string identity) =>
        identity.Contains("file:projects/", StringComparison.OrdinalIgnoreCase) && !identity.Contains("/evidence/attachments/", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(i|me|my|mine|myself)\b", RegexOptions.IgnoreCase)] private static partial Regex FirstPerson();
    [GeneratedRegex(@"(^|[^a-z])(cv|resume|résumé|curriculum[ _-]?vitae|profile|about[ _-]?me|job[ _-]?application|application[ _-]?form|personal[ _-]?data[ _-]?sheet|bio-?data)([^a-z]|$)", RegexOptions.IgnoreCase)] private static partial Regex PersonalRecordName();

    private static Regex Trigger(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
