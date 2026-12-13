using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Text;

/// <summary>
/// Structural chunker: splits on headings / segment boundaries first, then on paragraph boundaries,
/// keeping fenced code blocks and tables intact where they fit. Very small sections are merged with
/// their neighbour inside the same heading path so context is kept. Each chunk carries its heading path.
/// </summary>
public sealed partial class Chunker(int maxChars = 1800, int minChars = 200, int overlapChars = 0)
{
    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body)
    {
        var sections = SplitByHeadings(body);
        var drafts = new List<ChunkDraft>();
        foreach (var (path, text) in sections)
            foreach (var piece in SplitToSize(text))
                drafts.Add(new ChunkDraft(piece, path, null, null, null, 0));
        return Finish(MergeSmall(drafts));
    }

    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments)
    {
        var drafts = new List<ChunkDraft>();
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg.Text)) continue;
            // Markdown-like structure inside a segment is still respected.
            var inner = seg.Text.Contains("\n#") || seg.Text.StartsWith('#') ? SplitByHeadings(seg.Text) : [(seg.Section, seg.Text)];
            foreach (var (path, text) in inner)
                foreach (var piece in SplitToSize(text))
                    drafts.Add(new ChunkDraft(piece, path ?? seg.Section, seg.Page, seg.Sheet, seg.Timestamp, 0));
        }
        return Finish(MergeSmall(drafts));
    }

    private IReadOnlyList<ChunkDraft> Finish(List<ChunkDraft> drafts)
    {
        var result = new List<ChunkDraft>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var text = drafts[i].Text.Trim();
            if (overlapChars > 0 && i > 0 && drafts[i - 1].Section == drafts[i].Section)
            {
                var prev = drafts[i - 1].Text;
                var tail = prev.Length > overlapChars ? prev[^overlapChars..] : prev;
                var cut = tail.IndexOf(' ');
                if (cut > 0) tail = tail[(cut + 1)..];
                text = "… " + tail.Trim() + "\n" + text;
            }
            if (text.Length > 0) result.Add(drafts[i] with { Text = text, Ordinal = result.Count });
        }
        return result;
    }

    private List<ChunkDraft> MergeSmall(List<ChunkDraft> drafts)
    {
        var merged = new List<ChunkDraft>();
        foreach (var d in drafts)
        {
            if (string.IsNullOrWhiteSpace(d.Text)) continue;
            if (merged.Count > 0)
            {
                var last = merged[^1];
                var samePlace = last.Page == d.Page && last.Sheet == d.Sheet;
                var sameParent = SharesParent(last.Section, d.Section);
                if (samePlace && sameParent && (last.Text.Length < minChars || d.Text.Length < minChars)
                    && last.Text.Length + d.Text.Length + 2 <= maxChars)
                {
                    var common = CommonSection(last.Section, d.Section);
                    // When the path widens to the common parent, the first section's own heading would otherwise be lost
                    // from both the path and the text; keep it in the text as the later sections' headings are.
                    var head = last.Section is not null && common != last.Section
                        ? LeafHeading(last.Section) + "\n" + last.Text
                        : last.Text;
                    var joined = last.Section == d.Section || d.Section is null
                        ? head + "\n\n" + d.Text
                        : head + "\n\n" + LeafHeading(d.Section) + "\n" + d.Text;
                    merged[^1] = last with { Text = joined, Section = common };
                    continue;
                }
            }
            merged.Add(d);
        }
        return merged;
    }

    private static bool SharesParent(string? a, string? b)
    {
        if (a == b) return true;
        if (a is null || b is null) return true;
        var pa = a.Split(" > ");
        var pb = b.Split(" > ");
        return pa.Length > 0 && pb.Length > 0 && pa[0] == pb[0];
    }

    private static string? CommonSection(string? a, string? b)
    {
        if (a == b || b is null) return a;
        if (a is null) return b;
        var pa = a.Split(" > ");
        var pb = b.Split(" > ");
        var common = pa.Zip(pb).TakeWhile(x => x.First == x.Second).Select(x => x.First).ToArray();
        return common.Length == 0 ? a : string.Join(" > ", common);
    }

    private static string LeafHeading(string section) => "**" + section.Split(" > ")[^1] + "**";

    /// <summary>Splits Markdown into (heading path, text) sections, ignoring headings inside code fences.</summary>
    public static List<(string? Path, string Text)> SplitByHeadings(string body)
    {
        var result = new List<(string?, string)>();
        var stack = new List<(int Level, string Text)>();
        var sb = new StringBuilder();
        string? currentPath = null;
        var inFence = false;
        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")) inFence = !inFence;
            var h = inFence ? Match.Empty : HeadingRegex().Match(line);
            if (h.Success)
            {
                if (sb.ToString().Trim().Length > 0) result.Add((currentPath, sb.ToString()));
                sb.Clear();
                var level = h.Groups[1].Value.Length;
                stack.RemoveAll(x => x.Level >= level);
                stack.Add((level, h.Groups[2].Value.Trim()));
                currentPath = string.Join(" > ", stack.Select(x => x.Text));
                continue;
            }
            sb.Append(line).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) result.Add((currentPath, sb.ToString()));
        return result;
    }

    /// <summary>Splits text into pieces no longer than maxChars on block boundaries; code blocks stay whole when possible.</summary>
    public List<string> SplitToSize(string text)
    {
        text = text.Trim();
        if (text.Length <= maxChars) return text.Length == 0 ? [] : [text];

        var blocks = SplitBlocks(text);
        var pieces = new List<string>();
        var sb = new StringBuilder();
        foreach (var block in blocks)
        {
            if (sb.Length > 0 && sb.Length + block.Length + 2 > maxChars)
            {
                pieces.Add(sb.ToString().Trim());
                sb.Clear();
            }
            if (block.Length > maxChars)
            {
                foreach (var part in HardSplit(block)) pieces.Add(part);
                continue;
            }
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(block);
        }
        if (sb.ToString().Trim().Length > 0) pieces.Add(sb.ToString().Trim());
        return pieces;
    }

    private static List<string> SplitBlocks(string text)
    {
        var blocks = new List<string>();
        var sb = new StringBuilder();
        var inFence = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var t = line.TrimStart();
            if (t.StartsWith("```") || t.StartsWith("~~~"))
            {
                if (!inFence && sb.ToString().Trim().Length > 0) { blocks.Add(sb.ToString().Trim()); sb.Clear(); }
                inFence = !inFence;
                sb.Append(line).Append('\n');
                if (!inFence) { blocks.Add(sb.ToString().Trim()); sb.Clear(); }
                continue;
            }
            if (!inFence && line.Trim().Length == 0)
            {
                if (sb.ToString().Trim().Length > 0) blocks.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }
            sb.Append(line).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) blocks.Add(sb.ToString().Trim());
        return blocks;
    }

    private IEnumerable<string> HardSplit(string block)
    {
        // Prefer sentence / line boundaries; fall back to a hard cut. A line break stays a line break: joining the lines of a
        // long form page with spaces ran every label into its value and the next label (2026-12-08, a job application form).
        var sentences = SentenceSplit().Matches(block + "\n").Select(m => (Text: m.Groups[1].Value, Break: m.Groups[2].Value.Contains('\n') ? '\n' : ' '));
        var sb = new StringBuilder();
        foreach (var (s, brk) in sentences)
        {
            if (s.Length == 0) continue;
            if (s.Length > maxChars)
            {
                if (sb.Length > 0) { yield return sb.ToString().Trim(); sb.Clear(); }
                for (var i = 0; i < s.Length; i += maxChars)
                    yield return s.Substring(i, Math.Min(maxChars, s.Length - i)).Trim();
                continue;
            }
            if (sb.Length + s.Length + 1 > maxChars) { yield return sb.ToString().Trim(); sb.Clear(); }
            sb.Append(s).Append(brk);
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString().Trim();
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    /// <summary>A sentence or line (group 1) and the separator after it (group 2: a line break, or spaces after . ! ?).</summary>
    [GeneratedRegex(@"(.*?(?:[.!?](?=\s)|(?=\n)))(\s*\n|\s+)", RegexOptions.Singleline)]
    private static partial Regex SentenceSplit();
}
