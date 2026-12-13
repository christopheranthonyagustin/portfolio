using System.Text.RegularExpressions;
using Mindora.Core.Obsidian;

namespace Mindora.Core.Quality;

/// <summary>Audit categories for a Markdown note. The order of the enum is not a ranking.</summary>
public enum NoteCategory
{
    Healthy,
    /// <summary>A hub/index note: mostly links, little prose. Healthy when its links resolve.</summary>
    Index,
    Incomplete,
    Empty,
    TitleOnly,
    EmptyHeadings,
    Placeholder,
    Duplicate,
    Malformed,
    Unsupported,
    Outdated,
    NeedsReview,
    /// <summary>Documentation of a third-party library inside a code folder.</summary>
    ThirdParty
}

public static class Severity
{
    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";
    public const string Info = "info";
    public static int Rank(string s) => s switch { High => 3, Medium => 2, Low => 1, _ => 0 };
}

public sealed record NoteIssue(string Code, string Severity, string Message);

public sealed record NoteAssessment(
    NoteCategory Category,
    string Severity,
    int MeaningfulChars,
    int Words,
    int Headings,
    int EmptySections,
    int LinkLines,
    IReadOnlyList<NoteIssue> Issues);

/// <summary>Result of the publish gate for a Mindora-generated note.</summary>
public sealed record GateResult(bool Ok, IReadOnlyList<string> Problems)
{
    public string Summary => Ok ? "ok" : string.Join("; ", Problems);
}

/// <summary>
/// Content-quality rules for Markdown notes. <see cref="Assess"/> classifies any note (used by the vault audit);
/// <see cref="ValidateGenerated"/> is the publish gate for Mindora's own notes, with rules per note type. A note is never
/// judged "useful" only because the file exists or has a title.
/// </summary>
public static partial class NoteQuality
{
    /// <summary>Below this many words of prose (outside headings, provenance and link lists) a note is too thin to use.</summary>
    public const int MinUsefulWords = 25;

    public static NoteAssessment Assess(string text, string? fileNameWithoutExtension = null)
    {
        var issues = new List<NoteIssue>();
        if (string.IsNullOrWhiteSpace(text))
            return new(NoteCategory.Empty, Severity.High, 0, 0, 0, 0, 0, [new("empty", Severity.High, "The file is empty.")]);

        var note = ObsidianParser.Parse(text, fileNameWithoutExtension);
        if (!note.FrontmatterValid) issues.Add(new("frontmatter-invalid", Severity.High, "YAML frontmatter cannot be parsed; Obsidian ignores its properties."));
        if (UnclosedFence(note.Body)) issues.Add(new("unclosed-code-fence", Severity.Medium, "A ``` code block is never closed; everything after it renders as code."));

        var (prose, linkLines) = Meaningful(note.Body);
        var words = WordCount(prose);
        var meaningfulChars = prose.Count(char.IsLetterOrDigit);
        var emptySections = EmptySections(note.Body);
        var headingCount = note.Headings.Count;

        NoteCategory category;
        string severity;
        if (!note.FrontmatterValid || issues.Any(i => i.Code == "unclosed-code-fence"))
        {
            category = NoteCategory.Malformed;
            severity = issues.Max(i => Severity.Rank(i.Severity)) >= 3 ? Severity.High : Severity.Medium;
        }
        else if (PlaceholderRegex().IsMatch(prose) && words < 60)
        {
            category = NoteCategory.Placeholder; severity = Severity.Medium;
            issues.Add(new("placeholder", Severity.Medium, $"Placeholder text (\"{PlaceholderRegex().Match(prose).Value.Trim()}\") and only {words} words of content."));
        }
        else if (words <= 2 && linkLines == 0 && headingCount == 0)
        {
            category = NoteCategory.Empty; severity = Severity.High;
            issues.Add(new("no-body", Severity.High, note.FrontmatterBlock.Length > 0 ? "Only frontmatter; no body." : "No meaningful text (only whitespace or a few characters)."));
        }
        else if (words <= 2 && linkLines == 0 && headingCount <= 1)
        {
            category = NoteCategory.TitleOnly; severity = Severity.High;
            issues.Add(new("title-only", Severity.High, "Only a title; no body content."));
        }
        else if (words <= 2 && linkLines == 0)
        {
            category = NoteCategory.EmptyHeadings; severity = Severity.High;
            issues.Add(new("empty-headings", Severity.High, $"{headingCount} headings and no content under any of them."));
        }
        else if (linkLines >= 3 && words < 40)
        {
            category = NoteCategory.Index; severity = Severity.Info;
        }
        else if (words < MinUsefulWords)
        {
            category = NoteCategory.Incomplete; severity = Severity.Medium;
            issues.Add(new("thin", Severity.Medium, $"Only {words} words of content."));
        }
        else
        {
            category = NoteCategory.Healthy; severity = Severity.Info;
        }

        if (emptySections > 0 && category is NoteCategory.Healthy or NoteCategory.Index or NoteCategory.Incomplete)
        {
            var leafSections = Math.Max(1, LeafSections(note.Body));
            var sev = emptySections * 2 >= leafSections ? Severity.Medium : Severity.Low;
            issues.Add(new("empty-sections", sev, $"{emptySections} of {leafSections} sections have a heading but no content."));
            if (category == NoteCategory.Healthy && sev == Severity.Medium) { category = NoteCategory.Incomplete; severity = Severity.Medium; }
            else if (category == NoteCategory.Healthy) severity = Severity.Low;
        }
        if (category is NoteCategory.Healthy or NoteCategory.Index && PlaceholderRegex().Match(prose) is { Success: true } ph)
            issues.Add(new("placeholder-text", Severity.Low, $"Contains placeholder text (\"{ph.Value.Trim()}\")."));

        return new(category, severity, meaningfulChars, words, headingCount, emptySections, linkLines, issues);
    }

    /// <summary>
    /// Publish gate for Mindora-generated notes. A note that fails is not published as successful; it is recorded as
    /// needing review instead. Rules depend on the note type: a document note needs quoted key points, a conversation note
    /// its question and transcript, and every generated note its provenance.
    /// </summary>
    public static GateResult ValidateGenerated(string text, string kind)
    {
        var problems = new List<string>();
        var a = Assess(text);
        // Placeholder words inside quoted source sentences or the transcript are evidence, so only Mindora's own prose is checked for them (below).
        if (a.Category is NoteCategory.Empty or NoteCategory.TitleOnly or NoteCategory.EmptyHeadings or NoteCategory.Malformed)
            problems.Add($"content is {Describe(a.Category)}");
        var note = ObsidianParser.Parse(text);
        if (note.MindoraId is null) problems.Add("no mindora_id");
        if (!note.Frontmatter.ContainsKey("evidence_status")) problems.Add("no evidence_status");
        if (!note.Frontmatter.ContainsKey("source") && !note.Frontmatter.ContainsKey("conversation_url")) problems.Add("no source in frontmatter (missing citation)");
        if (!note.Body.Contains("[!note] Provenance", StringComparison.Ordinal)) problems.Add("no provenance callout (missing citation)");
        if (PlaceholderRegex().Match(AuthoredProse(note.Body)) is { Success: true } ph) problems.Add($"placeholder text \"{ph.Value.Trim()}\"");
        var transcriptAt = note.Body.IndexOf("## Transcript", StringComparison.Ordinal);
        if (EmptySections(transcriptAt >= 0 ? note.Body[..transcriptAt] : note.Body) > 0) problems.Add("a section has a heading but no content");

        switch (kind)
        {
            case "document-knowledge":
            {
                var points = Section(note.Body, "Key points");
                if (points is null) problems.Add("no Key points section");
                else if (!Regex.IsMatch(points, @"^- “[^”]{20,}”", RegexOptions.Multiline)) problems.Add("Key points has no quoted sentence from the document");
                break;
            }
            case "learning-record" or "technical-artifact" or "decision-record" or "project-history" or "workflow" or "research":
            {
                if (string.IsNullOrWhiteSpace(Section(note.Body, "Question"))) problems.Add("no captured question");
                if (transcriptAt < 0 || WordCount(note.Body[transcriptAt..]) < 12) problems.Add("no transcript");
                break;
            }
        }
        return new(problems.Count == 0, problems);
    }

    public static string Describe(NoteCategory c) => c switch
    {
        NoteCategory.Healthy => "healthy",
        NoteCategory.Index => "an index (links)",
        NoteCategory.Incomplete => "incomplete",
        NoteCategory.Empty => "empty",
        NoteCategory.TitleOnly => "title only",
        NoteCategory.EmptyHeadings => "empty headings only",
        NoteCategory.Placeholder => "a placeholder",
        NoteCategory.Duplicate => "a duplicate",
        NoteCategory.Malformed => "malformed",
        NoteCategory.Unsupported => "unsupported or unverified",
        NoteCategory.Outdated => "outdated or superseded",
        NoteCategory.ThirdParty => "third-party library docs",
        _ => "in need of manual review"
    };

    /// <summary>
    /// The prose of a body: without headings, Mindora's provenance callout, "Project:" lines, horizontal rules, and lines
    /// that are only links (counted separately as link lines). Code blocks count as content.
    /// </summary>
    public static (string Prose, int LinkLines) Meaningful(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var keep = new List<string>();
        var linkLines = 0;
        var inProvenance = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("> [!note] Provenance", StringComparison.Ordinal)) { inProvenance = true; continue; }
            if (inProvenance)
            {
                if (line.StartsWith('>')) continue;
                inProvenance = false;
            }
            if (line.Length == 0 || HeadingLine().IsMatch(line) || Regex.IsMatch(line, @"^([-*_]\s*){3,}$")) continue;
            if (line.StartsWith("Project:", StringComparison.Ordinal)) continue;
            var withoutLinks = LinkOrUrl().Replace(Regex.Replace(line, @"^([-*+]|\d+[.)])\s+(\[[ xX]\]\s+)?", ""), "").Trim(' ', ',', ';', '·', '-', '|', '>');
            if (withoutLinks.Count(char.IsLetterOrDigit) == 0 && LinkOrUrl().IsMatch(line)) { linkLines++; continue; }
            if (Regex.IsMatch(line, @"^([-*+]|\d+[.)])\s*(\[[ xX]\])?\s*$")) continue; // empty list item
            keep.Add(line);
        }
        return (string.Join("\n", keep), linkLines);
    }

    /// <summary>Prose Mindora wrote itself: without the transcript, code blocks and quoted source sentences (those are evidence, not filler).</summary>
    private static string AuthoredProse(string body)
    {
        var i = body.IndexOf("## Transcript", StringComparison.Ordinal);
        var s = i >= 0 ? body[..i] : body;
        s = Regex.Replace(s, @"^(```|~~~)[\s\S]*?^\1[^\n]*$", "", RegexOptions.Multiline);
        var lines = Meaningful(s).Prose.Split('\n').Where(l => !l.StartsWith("- “", StringComparison.Ordinal));
        return string.Join("\n", lines);
    }

    public static int WordCount(string s) => Regex.Matches(s, @"[\p{L}\p{N}][\p{L}\p{N}'’\-]*").Count;

    /// <summary>Leaf sections (a heading not directly followed by a deeper heading) that have no content before the next heading.</summary>
    public static int EmptySections(string body) => SectionContents(body).Count(s => s.IsLeaf && s.Empty);

    private static int LeafSections(string body) => SectionContents(body).Count(s => s.IsLeaf);

    private static List<(int Level, bool IsLeaf, bool Empty)> SectionContents(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var heads = new List<(int Line, int Level)>();
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("```") || t.StartsWith("~~~")) inFence = !inFence;
            if (inFence) continue;
            var m = HeadingLine().Match(lines[i].Trim());
            if (m.Success) heads.Add((i, m.Groups[1].Value.Length));
        }
        var result = new List<(int, bool, bool)>();
        for (var h = 0; h < heads.Count; h++)
        {
            var (line, level) = heads[h];
            if (level == 1 && h == 0) continue; // the title itself is not a section
            var end = h + 1 < heads.Count ? heads[h + 1].Line : lines.Length;
            var isLeaf = h + 1 >= heads.Count || heads[h + 1].Level <= level;
            var content = string.Join("\n", lines[(line + 1)..end]);
            var empty = content.Count(char.IsLetterOrDigit) == 0;
            result.Add((level, isLeaf, empty));
        }
        return result;
    }

    /// <summary>Text of the section with this heading (any level), up to the next heading of the same or a higher level.</summary>
    public static string? Section(string body, string heading)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = HeadingLine().Match(lines[i].Trim());
            if (!m.Success || !m.Groups[2].Value.Trim().Equals(heading, StringComparison.OrdinalIgnoreCase)) continue;
            var level = m.Groups[1].Value.Length;
            var end = i + 1;
            while (end < lines.Length && !(HeadingLine().Match(lines[end].Trim()) is { Success: true } n && n.Groups[1].Value.Length <= level)) end++;
            return string.Join("\n", lines[(i + 1)..end]).Trim();
        }
        return null;
    }

    private static bool UnclosedFence(string body)
    {
        var open = false;
        foreach (var l in body.Replace("\r\n", "\n").Split('\n'))
            if (l.TrimStart().StartsWith("```")) open = !open;
        return open;
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")] private static partial Regex HeadingLine();
    [GeneratedRegex(@"!?\[\[[^\]\r\n]+\]\]|!?\[[^\]\r\n]*\]\([^)\s]+\)|https?://\S+")] private static partial Regex LinkOrUrl();
    [GeneratedRegex(@"\b(TODO|TBD|TBA|FIXME|lorem ipsum|coming soon|placeholder|to be (added|written|completed|filled)|fill (this|me) in|write (something|here))\b|\(No clear sentences could be extracted", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderRegex();
}
