using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Text;

/// <summary>Chunking configuration. Sizes are characters; no single size is assumed to suit every source (measure with <c>mindora eval</c>).</summary>
public sealed record ChunkingConfig(string Strategy = ChunkingStrategies.Structure, int MaxChars = 1800, int MinChars = 200, int OverlapChars = 0)
{
    public override string ToString() => $"{Strategy}(max={MaxChars}, min={MinChars}, overlap={OverlapChars})";
}

/// <summary>Turns a note body or extracted segments into chunk drafts. Every strategy keeps page/sheet/timestamp provenance.</summary>
public interface IChunkingStrategy
{
    string Name { get; }
    ChunkingConfig Config { get; }
    IReadOnlyList<ChunkDraft> ChunkMarkdown(string body);
    IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments);
}

/// <summary>
/// The chunking strategies Mindora can index with. "structure" is the production default (heading-aware, block-aware,
/// small sections merged); the others exist so the choice can be measured rather than assumed.
/// </summary>
public static partial class ChunkingStrategies
{
    /// <summary>
    /// Bumped whenever chunking code changes its output for the same input, so evaluation indexes built by older code are
    /// not reused. 2: merged small sections keep the first section's heading in the text.
    /// </summary>
    public const string AlgorithmVersion = "2";

    public const string Fixed = "fixed";
    public const string Recursive = "recursive";
    public const string Structure = "structure";
    public const string MarkdownSection = "markdown-section";
    public const string Paragraph = "paragraph";
    public const string Conversation = "conversation";
    public const string TableAware = "table-aware";
    public const string ParentChild = "parent-child";

    public static readonly IReadOnlyList<string> All = [Fixed, Recursive, Structure, MarkdownSection, Paragraph, Conversation, TableAware, ParentChild];

    public static IChunkingStrategy Create(ChunkingConfig c)
    {
        if (c.MaxChars < 100) throw new ArgumentException("MaxChars must be at least 100.");
        if (c.OverlapChars < 0 || c.OverlapChars >= c.MaxChars / 2) throw new ArgumentException("OverlapChars must be between 0 and half of MaxChars.");
        return c.Strategy.ToLowerInvariant() switch
        {
            Fixed => new FixedSizeStrategy(c),
            Recursive => new RecursiveStrategy(c),
            Structure => new StructureStrategy(c),
            MarkdownSection => new MarkdownSectionStrategy(c),
            Paragraph => new ParagraphStrategy(c),
            Conversation => new ConversationStrategy(c),
            TableAware => new TableAwareStrategy(c),
            ParentChild => new ParentChildStrategy(c),
            _ => throw new ArgumentException($"Unknown chunking strategy '{c.Strategy}'. Known: {string.Join(", ", All)}.")
        };
    }

    // ------------------------------------------------------------------ shared helpers

    /// <summary>Heading path at every line of a Markdown body (fenced code ignored).</summary>
    internal static List<(string? Path, string Line)> LinesWithPaths(string body)
    {
        var result = new List<(string?, string)>();
        var stack = new List<(int Level, string Text)>();
        string? path = null;
        var inFence = false;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var t = line.TrimStart();
            if (t.StartsWith("```") || t.StartsWith("~~~")) inFence = !inFence;
            var h = inFence ? Match.Empty : Heading().Match(line);
            if (h.Success)
            {
                var level = h.Groups[1].Value.Length;
                stack.RemoveAll(x => x.Level >= level);
                stack.Add((level, h.Groups[2].Value.Trim()));
                path = string.Join(" > ", stack.Select(x => x.Text));
            }
            result.Add((path, line));
        }
        return result;
    }

    /// <summary>Blank-line separated blocks with the heading path in force at each block's start; fences stay whole.</summary>
    internal static List<(string? Path, string Text)> Blocks(string body)
    {
        var blocks = new List<(string?, string)>();
        var sb = new StringBuilder();
        string? start = null;
        var inFence = false;
        foreach (var (path, line) in LinesWithPaths(body))
        {
            var t = line.TrimStart();
            var fence = t.StartsWith("```") || t.StartsWith("~~~");
            if (!inFence && !fence && line.Trim().Length == 0)
            {
                if (sb.ToString().Trim().Length > 0) blocks.Add((start, sb.ToString().Trim()));
                sb.Clear();
                continue;
            }
            if (sb.Length == 0) start = path;
            sb.Append(line).Append('\n');
            if (fence) inFence = !inFence;
        }
        if (sb.ToString().Trim().Length > 0) blocks.Add((start, sb.ToString().Trim()));
        return blocks;
    }

    /// <summary>Cuts text at the last whitespace before <paramref name="max"/> (hard cut when there is none).</summary>
    internal static IEnumerable<string> Windows(string text, int max, int overlap)
    {
        text = text.Trim();
        var pos = 0;
        while (pos < text.Length)
        {
            var end = Math.Min(text.Length, pos + max);
            if (end < text.Length)
            {
                var ws = text.LastIndexOfAny([' ', '\n', '\t'], end - 1, end - pos);
                if (ws > pos + max / 2) end = ws;
            }
            var piece = text[pos..end].Trim();
            if (piece.Length > 0) yield return piece;
            if (end >= text.Length) break;
            var next = end - overlap;
            if (overlap > 0)
            {
                var ws = text.IndexOfAny([' ', '\n'], Math.Max(pos + 1, next));
                if (ws > 0 && ws < end) next = ws + 1;
            }
            pos = Math.Max(next, pos + 1);
        }
    }

    /// <summary>Packs parts into pieces of at most <paramref name="max"/> characters; oversized parts are windowed.</summary>
    internal static List<(string? Path, string Text)> Pack(IEnumerable<(string? Path, string Text)> parts, int max, int overlap, string joiner = "\n\n", bool breakOnPathChange = false)
    {
        var result = new List<(string?, string)>();
        var sb = new StringBuilder();
        string? path = null;
        string lastPart = "";
        void Flush()
        {
            if (sb.ToString().Trim().Length > 0) result.Add((path, sb.ToString().Trim()));
            sb.Clear();
        }
        foreach (var (p, text) in parts)
        {
            if (text.Length > max)
            {
                Flush();
                foreach (var w in Windows(text, max, overlap)) result.Add((p, w));
                lastPart = "";
                continue;
            }
            if (sb.Length > 0 && (sb.Length + joiner.Length + text.Length > max || (breakOnPathChange && p != path)))
            {
                Flush();
                if (overlap > 0 && lastPart.Length > 0)
                {
                    var tail = lastPart.Length > overlap ? lastPart[^overlap..] : lastPart;
                    var cut = tail.IndexOf(' ');
                    if (cut > 0 && cut < tail.Length - 1) tail = tail[(cut + 1)..];
                    if (tail.Length + joiner.Length + text.Length <= max) sb.Append(tail.Trim()).Append(joiner);
                }
            }
            if (sb.Length == 0) path = p;
            else sb.Append(joiner);
            sb.Append(text);
            lastPart = text;
        }
        Flush();
        return result;
    }

    internal static IReadOnlyList<ChunkDraft> Number(IEnumerable<ChunkDraft> drafts) =>
        drafts.Where(d => d.Text.Trim().Length > 0).Select((d, i) => d with { Text = d.Text.Trim(), Ordinal = i }).ToList();

    internal static IReadOnlyList<ChunkDraft> PerSegment(IEnumerable<ExtractedSegment> segments, Func<string, IEnumerable<(string? Path, string Text)>> chunk) =>
        Number(segments.Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .SelectMany(s => chunk(s.Text).Select(p => new ChunkDraft(p.Text, p.Path ?? s.Section, s.Page, s.Sheet, s.Timestamp, 0))));

    internal static bool IsTableLine(string line) => line.TrimStart().StartsWith('|');

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$")] internal static partial Regex Heading();
}

/// <summary>Production default: heading-aware, block-aware, small sections merged (the original <see cref="Chunker"/>).</summary>
public sealed class StructureStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private readonly Chunker _chunker = new(c.MaxChars, c.MinChars, c.OverlapChars);
    public string Name => ChunkingStrategies.Structure;
    public ChunkingConfig Config => c;
    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) => _chunker.ChunkMarkdown(body);
    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) => _chunker.ChunkSegments(segments);
}

/// <summary>Naive baseline: fixed character windows with overlap; ignores headings and blocks (no section metadata).</summary>
public sealed class FixedSizeStrategy(ChunkingConfig c) : IChunkingStrategy
{
    public string Name => ChunkingStrategies.Fixed;
    public ChunkingConfig Config => c;
    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) =>
        ChunkingStrategies.Number(ChunkingStrategies.Windows(body, c.MaxChars, c.OverlapChars).Select(t => new ChunkDraft(t, null, null, null, null, 0)));
    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        ChunkingStrategies.PerSegment(segments, t => ChunkingStrategies.Windows(t, c.MaxChars, c.OverlapChars).Select(w => ((string?)null, w)));
}

/// <summary>Recursive character splitting: tries headings, blank lines, lines, sentences, then words, and packs pieces up to the size.</summary>
public sealed partial class RecursiveStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private static readonly string[] Separators = ["\n# ", "\n## ", "\n### ", "\n\n", "\n", ". ", " "];
    public string Name => ChunkingStrategies.Recursive;
    public ChunkingConfig Config => c;

    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body)
    {
        var pieces = ChunkingStrategies.Pack(Split(body, 0).Select(p => ((string?)null, p)), c.MaxChars, c.OverlapChars, "\n");
        return ChunkingStrategies.Number(WithPaths(body, pieces.Select(p => p.Text)).Select(p => new ChunkDraft(p.Text, p.Path, null, null, null, 0)));
    }

    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        ChunkingStrategies.PerSegment(segments, t => ChunkingStrategies.Pack(Split(t, 0).Select(p => ((string?)null, p)), c.MaxChars, c.OverlapChars, "\n"));

    private List<string> Split(string text, int level)
    {
        text = text.Trim();
        if (text.Length <= c.MaxChars || level >= Separators.Length) return text.Length == 0 ? [] : level >= Separators.Length ? ChunkingStrategies.Windows(text, c.MaxChars, 0).ToList() : [text];
        var sep = Separators[level];
        var parts = text.Split(sep);
        if (parts.Length == 1) return Split(text, level + 1);
        var result = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            // Keep the separator's meaningful part (heading marks, full stops) with the text it belongs to.
            var p = i == 0 ? parts[i] : sep.TrimStart('\n') == ". " ? parts[i] : sep.TrimStart('\n') + parts[i];
            if (i < parts.Length - 1 && sep == ". ") p += ".";
            result.AddRange(Split(p, level + 1));
        }
        return result;
    }

    /// <summary>Assigns each piece the heading path in force where the piece starts in the body.</summary>
    internal static IEnumerable<(string? Path, string Text)> WithPaths(string body, IEnumerable<string> pieces)
    {
        var lines = ChunkingStrategies.LinesWithPaths(body);
        var offsets = new List<(int Offset, string? Path)>();
        var pos = 0;
        foreach (var (path, line) in lines) { offsets.Add((pos, path)); pos += line.Length + 1; }
        var cursor = 0;
        foreach (var piece in pieces)
        {
            var probe = piece.Length > 40 ? piece[..40] : piece;
            var at = body.IndexOf(probe, cursor, StringComparison.Ordinal);
            if (at < 0) at = cursor; else cursor = at;
            var path = offsets.LastOrDefault(o => o.Offset <= at).Path;
            // A piece that starts with its own heading belongs to that heading.
            var h = ChunkingStrategies.Heading().Match(piece.Split('\n')[0]);
            if (h.Success) path = lines.Skip(offsets.FindLastIndex(o => o.Offset <= at)).Select(l => l.Path).FirstOrDefault(p => p is not null && p.EndsWith(h.Groups[2].Value.Trim())) ?? path;
            yield return (path, piece);
        }
    }
}

/// <summary>One chunk per heading section; oversized sections split on blocks. Small sections are not merged.</summary>
public sealed class MarkdownSectionStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private readonly Chunker _sizer = new(c.MaxChars, 0, 0);
    public string Name => ChunkingStrategies.MarkdownSection;
    public ChunkingConfig Config => c;

    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) =>
        ChunkingStrategies.Number(Chunker.SplitByHeadings(body).SelectMany(s => _sizer.SplitToSize(s.Text).Select(p => new ChunkDraft(p, s.Path, null, null, null, 0))));

    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        ChunkingStrategies.PerSegment(segments, t => Chunker.SplitByHeadings(t).SelectMany(s => _sizer.SplitToSize(s.Text).Select(p => (s.Path, p))));
}

/// <summary>Packs whole paragraphs up to the size, across heading boundaries (heading path of the first paragraph).</summary>
public sealed class ParagraphStrategy(ChunkingConfig c) : IChunkingStrategy
{
    public string Name => ChunkingStrategies.Paragraph;
    public ChunkingConfig Config => c;
    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) =>
        ChunkingStrategies.Number(ChunkingStrategies.Pack(ChunkingStrategies.Blocks(body), c.MaxChars, c.OverlapChars).Select(p => new ChunkDraft(p.Text, p.Path, null, null, null, 0)));
    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        ChunkingStrategies.PerSegment(segments, t => ChunkingStrategies.Pack(ChunkingStrategies.Blocks(t), c.MaxChars, c.OverlapChars));
}

/// <summary>
/// Conversation-aware: keeps a prompt together with its response(s) as one exchange, splitting only oversized exchanges.
/// Recognizes Mindora's conversation notes ("**You** · turn n") and common "User:/Assistant:" transcripts; other text uses "structure".
/// </summary>
public sealed partial class ConversationStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private readonly StructureStrategy _fallback = new(c);
    private readonly Chunker _sizer = new(c.MaxChars, 0, c.OverlapChars);
    public string Name => ChunkingStrategies.Conversation;
    public ChunkingConfig Config => c;

    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body)
    {
        var lines = ChunkingStrategies.LinesWithPaths(body);
        var turnStarts = lines.Select((l, i) => (l, i)).Where(x => Turn().IsMatch(x.l.Line)).Select(x => x.i).ToList();
        if (turnStarts.Count < 2) return _fallback.ChunkMarkdown(body);

        var drafts = new List<ChunkDraft>();
        // Text before the first turn (title, provenance, summary) is chunked structurally.
        var preamble = string.Join("\n", lines.Take(turnStarts[0]).Select(l => l.Line));
        if (preamble.Trim().Length > 0) drafts.AddRange(_fallback.ChunkMarkdown(preamble));

        // Exchanges: a user turn plus every following non-user turn.
        var exchanges = new List<(int Start, int End)>();
        for (var t = 0; t < turnStarts.Count; t++)
        {
            var end = t + 1 < turnStarts.Count ? turnStarts[t + 1] : lines.Count;
            if (exchanges.Count > 0 && !UserTurn().IsMatch(lines[turnStarts[t]].Line))
                exchanges[^1] = (exchanges[^1].Start, end);
            else exchanges.Add((turnStarts[t], end));
        }
        foreach (var (start, end) in exchanges)
        {
            var text = string.Join("\n", lines.Skip(start).Take(end - start).Select(l => l.Line)).Trim();
            var path = lines[start].Path;
            foreach (var piece in _sizer.SplitToSize(text)) drafts.Add(new ChunkDraft(piece, path, null, null, null, 0));
        }
        return ChunkingStrategies.Number(drafts);
    }

    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) => _fallback.ChunkSegments(segments);

    [GeneratedRegex(@"^\s*(\*\*[^*]{1,40}\*\*\s*·\s*turn\s+\d+|(\*\*)?(user|you|assistant|chatgpt|claude|gemini|human|ai)(\*\*)?\s*:)", RegexOptions.IgnoreCase)] private static partial Regex Turn();
    [GeneratedRegex(@"^\s*(\*\*(you|user|human)\*\*|(user|you|human)\s*:)", RegexOptions.IgnoreCase)] private static partial Regex UserTurn();
}

/// <summary>
/// Table-aware: like "structure", but a Markdown table larger than the size is split into groups of whole rows and
/// every group repeats the header row, so no row loses its column names (the structural chunker would cut such a
/// table by line and join rows).
/// </summary>
public sealed class TableAwareStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private readonly Chunker _chunker = new(c.MaxChars, c.MinChars, c.OverlapChars);
    public string Name => ChunkingStrategies.TableAware;
    public ChunkingConfig Config => c;

    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) => _chunker.ChunkMarkdown(PrepareTables(body));
    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        _chunker.ChunkSegments(segments.Select(s => s with { Text = PrepareTables(s.Text) }));

    /// <summary>Rewrites each oversized table as blank-line separated row groups that each start with the header.</summary>
    public string PrepareTables(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        var sb = new StringBuilder();
        var i = 0;
        while (i < lines.Length)
        {
            if (ChunkingStrategies.IsTableLine(lines[i]) && i + 1 < lines.Length && IsSeparator(lines[i + 1]))
            {
                var start = i;
                var end = i + 2;
                while (end < lines.Length && ChunkingStrategies.IsTableLine(lines[end])) end++;
                var table = lines[start..end];
                var size = table.Sum(l => l.Length + 1);
                if (size <= c.MaxChars) { foreach (var l in table) sb.Append(l).Append('\n'); }
                else
                {
                    var header = table[0] + "\n" + table[1] + "\n";
                    var group = new StringBuilder(header);
                    foreach (var row in table[2..])
                    {
                        if (group.Length > header.Length && group.Length + row.Length + 1 > c.MaxChars)
                        {
                            sb.Append(group).Append('\n');
                            group.Clear().Append(header);
                        }
                        group.Append(row).Append('\n');
                    }
                    sb.Append(group);
                }
                i = end;
                continue;
            }
            sb.Append(lines[i]).Append('\n');
            i++;
        }
        return sb.ToString();
    }

    internal static bool IsSeparator(string line) => ChunkingStrategies.IsTableLine(line) && line.Trim().Trim('|').Split('|')
        .All(cell => cell.Trim().Trim(':').Length > 0 && cell.Trim().Trim(':').All(ch => ch == '-'));
}
/// <summary>
/// Parent-child: small child chunks (a quarter of the size, paragraph-packed inside one section) are indexed for precise
/// matching; context assembly can expand a matched child to its whole parent section (Retrieval.ContextParentExpansion).
/// </summary>
public sealed class ParentChildStrategy(ChunkingConfig c) : IChunkingStrategy
{
    private int ChildChars => Math.Max(100, c.MaxChars / 4);
    public string Name => ChunkingStrategies.ParentChild;
    public ChunkingConfig Config => c;

    public IReadOnlyList<ChunkDraft> ChunkMarkdown(string body) =>
        ChunkingStrategies.Number(ChunkingStrategies.Pack(ChunkingStrategies.Blocks(body), ChildChars, c.OverlapChars, breakOnPathChange: true)
            .Select(p => new ChunkDraft(p.Text, p.Path, null, null, null, 0)));

    public IReadOnlyList<ChunkDraft> ChunkSegments(IEnumerable<ExtractedSegment> segments) =>
        ChunkingStrategies.PerSegment(segments, t => ChunkingStrategies.Pack(ChunkingStrategies.Blocks(t), ChildChars, c.OverlapChars, breakOnPathChange: true));
}
