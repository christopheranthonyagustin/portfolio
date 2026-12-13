using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Publishing;

namespace Mindora.Infrastructure.Ingestion;

/// <summary>
/// A readable Markdown copy of the text Mindora extracted from a file: one section per page, rows of two or more cells as
/// Markdown tables. The text is shown as extracted (no correction, no summary); characters that Markdown or Obsidian would
/// read as structure (a heading, a link, a tag, a comment) are escaped so the text stays text.
/// </summary>
public static partial class ExtractedTextNote
{
    public static string KeyFor(string sha) => $"document:text:{sha[..16]}";

    public static string Build(ExtractionResult r, string fileRel, string attachmentNoteRel, string sha, DateTime extractedAt)
    {
        var pages = r.Metadata.TryGetValue("pages", out var p) ? p : r.Segments.Select(s => s.Page).Distinct().Count().ToString();
        var name = Path.GetFileName(fileRel);
        var nb = new NoteBuilder()
            .Front("type", "extracted-text")
            .Front("mindora_id", KeyFor(sha))
            .Front("mindora_kind", "extracted-text")
            .Front("source_file", $"[[{fileRel}]]")
            .Front("source_sha256", sha)
            .Front("attachment_note", $"[[{attachmentNoteRel[..^3]}]]")
            .Front("pages", pages)
            .Front("extractor", r.Extractor)
            .Front("extracted_at", extractedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            .Front("verification", "unverified")
            .Front("tags", new[] { "mindora/extracted-text" })
            .H1($"Text of {name}");
        nb.Callout("info", "Extracted text",
            $"The text Mindora read from [[{fileRel}]] ({pages} page(s), {r.Extractor}, {extractedAt:yyyy-MM-dd HH:mm} UTC), as extracted: " +
            "not corrected, not summarized. The original file is unchanged; check it before relying on a value.");
        foreach (var g in r.Segments.GroupBy(s => s.Page))
        {
            nb.H2(g.Key is { } n ? $"Page {n}" : "Text");
            nb.Raw(Render(string.Join("\n", g.Select(s => s.Text))));
        }
        return nb.Build();
    }

    /// <summary>Lines as lines; a run of two or more rows with the same number of " | " cells becomes a table.</summary>
    public static string Render(string text)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count;)
        {
            var cells = Cells(lines[i]);
            var j = i + 1;
            if (cells > 1) while (j < lines.Count && Cells(lines[j]) == cells) j++;
            if (cells > 1 && j - i >= 2)
            {
                if (sb.Length > 0) sb.Append('\n');
                for (var k = i; k < j; k++)
                {
                    sb.Append("| ").Append(string.Join(" | ", lines[k].Split(" | ").Select(c => Escape(c.Trim()).Replace("|", "\\|")))).Append(" |\n");
                    if (k == i) sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", cells))).Append('\n');
                }
                sb.Append('\n');
            }
            else
            {
                for (var k = i; k < j; k++) sb.Append(Escape(lines[k])).Append('\n');
            }
            i = j;
        }
        return sb.ToString().TrimEnd();
    }

    private static int Cells(string line) => line.Split(" | ").Length;

    private static string Escape(string line)
    {
        var s = line.Replace("[[", "\\[\\[").Replace("%%", "\\%\\%").Replace("==", "\\=\\=");
        s = InlineTag().Replace(s, "$1\\#");
        return LeadingMarkup().IsMatch(s) ? "\\" + s : s;
    }

    [GeneratedRegex(@"(^|\s)#(?=[\p{L}_])")] private static partial Regex InlineTag();
    [GeneratedRegex(@"^([#>|*+\-]|\d+[.)]\s)")] private static partial Regex LeadingMarkup();
}
