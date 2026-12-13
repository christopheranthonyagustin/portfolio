using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;

namespace Mindora.Core.Evaluation;

/// <summary>Chunking quality of one source (all ratios in [0,1]).</summary>
public sealed record ChunkQualityResult
{
    public int Chunks { get; init; }
    /// <summary>Share of the source's words (as a multiset) that appear in some chunk. Below 1 = text lost.</summary>
    public double Completeness { get; init; }
    /// <summary>Share of chunk words that repeat words already covered (overlap and duplication).</summary>
    public double Redundancy { get; init; }
    /// <summary>Share of chunks that start and end on a clean boundary (sentence, block, heading, list item, table row).</summary>
    public double BoundaryIntegrity { get; init; }
    public int SplitCodeBlocks { get; init; }
    public int HeaderlessTableFragments { get; init; }
    /// <summary>Lexical cohesion: mean word overlap of adjacent sentences inside a chunk (a proxy for semantic coherence).</summary>
    public double Cohesion { get; init; }
    /// <summary>Cohesion inside chunks minus cohesion across chunk boundaries: positive = cuts fall at topic shifts.</summary>
    public double BoundaryContrast { get; init; }
    /// <summary>Share of chunks that keep the heading path when the source has headings (null when it has none).</summary>
    public double? HeadingContext { get; init; }
    /// <summary>Share of chunks that keep page / sheet / timestamp when the source has them (null when it has none).</summary>
    public double? LocationProvenance { get; init; }
    /// <summary>Share of adjacent chunk pairs that share their boundary text (only meaningful with overlap).</summary>
    public double OverlapRate { get; init; }
    public IReadOnlyList<int> SizesChars { get; init; } = [];
    public int BelowMin { get; init; }
    public int AboveMax { get; init; }
}

public static partial class ChunkQuality
{
    public static ChunkQualityResult Measure(string sourceText, IReadOnlyList<ChunkDraft> chunks, ChunkingConfig config, bool sourceHasHeadings, bool sourceHasLocations)
    {
        var srcTokens = Bag(Fingerprints.Tokens(sourceText));
        var chunkTokens = chunks.SelectMany(c => Fingerprints.Tokens(c.Text)).ToList();
        var chunkBag = Bag(chunkTokens);
        var covered = srcTokens.Sum(kv => Math.Min(kv.Value, chunkBag.GetValueOrDefault(kv.Key)));
        var srcTotal = srcTokens.Values.Sum();
        // Headings that a strategy moves from the text into the chunk's section path are kept, not lost: completeness
        // also counts the words of each distinct section path (redundancy still looks at the text only).
        var withPaths = Bag(chunkTokens.Concat(chunks.Select(c => c.Section).Where(s => s is not null).Distinct()
            .SelectMany(s => Fingerprints.Tokens(s!.Replace(" > ", "\n")))));
        var keptWithPaths = srcTokens.Sum(kv => Math.Min(kv.Value, withPaths.GetValueOrDefault(kv.Key)));
        var completeness = srcTotal == 0 ? 1 : (double)keptWithPaths / srcTotal;
        var redundancy = chunkTokens.Count == 0 ? 0 : Math.Max(0, (double)(chunkTokens.Count - covered) / chunkTokens.Count);

        var clean = 0;
        var splitFences = 0;
        var headless = 0;
        var inner = new List<double>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var t = chunks[i].Text.Trim();
            var lines = t.Split('\n');
            var startOk = i == 0 || CleanStart(t);
            var endOk = i == chunks.Count - 1 || CleanEnd(t);
            if (startOk && endOk) clean++;
            if (lines.Count(l => l.TrimStart().StartsWith("```") || l.TrimStart().StartsWith("~~~")) % 2 == 1) splitFences++;
            if (lines.Length > 0 && ChunkingStrategies.IsTableLine(lines[0]) && !(lines.Length > 1 && TableAwareStrategy.IsSeparator(lines[1]))) headless++;
            var sentences = Sentences(t);
            for (var s = 1; s < sentences.Count; s++) inner.Add(Overlap(sentences[s - 1], sentences[s]));
        }
        var across = new List<double>();
        var overlapped = 0;
        for (var i = 1; i < chunks.Count; i++)
        {
            var prev = Sentences(chunks[i - 1].Text);
            var next = Sentences(chunks[i].Text);
            if (prev.Count > 0 && next.Count > 0) across.Add(Overlap(prev[^1], next[0]));
            var tail = Fingerprints.Tokens(chunks[i - 1].Text).TakeLast(8).ToList();
            var head = Fingerprints.Tokens(chunks[i].Text).Take(Math.Max(16, config.OverlapChars / 4)).ToHashSet();
            if (tail.Count >= 4 && tail.Count(head.Contains) >= tail.Count * 0.75) overlapped++;
        }
        var cohesion = inner.Count == 0 ? 0 : inner.Average();
        var contrast = cohesion - (across.Count == 0 ? 0 : across.Average());

        return new ChunkQualityResult
        {
            Chunks = chunks.Count,
            Completeness = completeness,
            Redundancy = redundancy,
            BoundaryIntegrity = chunks.Count == 0 ? 1 : (double)clean / chunks.Count,
            SplitCodeBlocks = splitFences,
            HeaderlessTableFragments = headless,
            Cohesion = cohesion,
            BoundaryContrast = contrast,
            HeadingContext = sourceHasHeadings && chunks.Count > 0 ? (double)chunks.Count(c => c.Section is not null) / chunks.Count : null,
            LocationProvenance = sourceHasLocations && chunks.Count > 0 ? (double)chunks.Count(c => c.Page is not null || c.Sheet is not null || c.Timestamp is not null) / chunks.Count : null,
            OverlapRate = chunks.Count < 2 ? 0 : (double)overlapped / (chunks.Count - 1),
            SizesChars = chunks.Select(c => c.Text.Length).ToList(),
            BelowMin = chunks.Count(c => c.Text.Length < config.MinChars),
            AboveMax = chunks.Count(c => c.Text.Length > config.MaxChars)
        };
    }

    public static bool HasHeadings(string markdown) => markdown.Split('\n').Any(l => ChunkingStrategies.Heading().IsMatch(l.TrimEnd('\r')));

    private static bool CleanStart(string t)
    {
        var c = t.TrimStart().FirstOrDefault();
        if (c == default) return true;
        if (t.StartsWith("… ")) t = t[2..]; // overlap marker of the structural chunker
        c = t.TrimStart().FirstOrDefault();
        return char.IsUpper(c) || char.IsDigit(c) || "#-*>|`[!(\"'“".Contains(c) || !char.IsLetter(c);
    }

    private static bool CleanEnd(string t)
    {
        var last = t.TrimEnd().Split('\n')[^1].Trim();
        if (last.Length == 0) return true;
        var c = last[^1];
        if (".!?:;)]\"'”`|*".Contains(c)) return true;
        // Short list items, headings and table/label lines end blocks without punctuation.
        return last.StartsWith('-') || last.StartsWith('*') || last.StartsWith('#') || Regex.IsMatch(last, @"^\d+[.)]\s") || last.Length < 60;
    }

    private static List<string> Sentences(string text) =>
        SentenceSplit().Split(text).Select(s => s.Trim()).Where(s => s.Count(char.IsLetter) >= 15).ToList();

    private static double Overlap(string a, string b)
    {
        var ta = Fusion.QueryTerms(a).ToHashSet();
        var tb = Fusion.QueryTerms(b).ToHashSet();
        if (ta.Count == 0 || tb.Count == 0) return 0;
        return (double)ta.Intersect(tb).Count() / Math.Min(ta.Count, tb.Count);
    }

    private static Dictionary<string, int> Bag(IEnumerable<string> tokens)
    {
        var d = new Dictionary<string, int>();
        foreach (var t in tokens) d[t] = d.GetValueOrDefault(t) + 1;
        return d;
    }

    [GeneratedRegex(@"(?<=[.!?])\s+|\n\s*\n")] private static partial Regex SentenceSplit();
}

/// <summary>Chunk quality of a corpus under one chunking configuration.</summary>
public sealed record ChunkQualitySummary(string Config, string Group, int Sources, int Chunks, double Completeness, double Redundancy, double BoundaryIntegrity,
    int SplitCodeBlocks, int HeaderlessTableFragments, double Cohesion, double BoundaryContrast, double? HeadingContext, double? LocationProvenance,
    double OverlapRate, Distribution SizeChars, Distribution SizeTokens, double BelowMinShare, double AboveMaxShare)
{
    public static ChunkQualitySummary Of(string config, string group, IReadOnlyList<ChunkQualityResult> r)
    {
        var sizes = r.SelectMany(x => x.SizesChars).Select(s => (double)s).ToList();
        var chunks = r.Sum(x => x.Chunks);
        double Avg(Func<ChunkQualityResult, double> f) => r.Count == 0 ? 0 : r.Average(f);
        double? AvgN(Func<ChunkQualityResult, double?> f) { var v = r.Select(f).Where(x => x is not null).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Average(); }
        return new(config, group, r.Count, chunks, Avg(x => x.Completeness), Avg(x => x.Redundancy), Avg(x => x.BoundaryIntegrity),
            r.Sum(x => x.SplitCodeBlocks), r.Sum(x => x.HeaderlessTableFragments), Avg(x => x.Cohesion), Avg(x => x.BoundaryContrast),
            AvgN(x => x.HeadingContext), AvgN(x => x.LocationProvenance), Avg(x => x.OverlapRate),
            Distribution.Of(sizes), Distribution.Of(sizes.Select(s => (double)Tokens.Estimate((int)s))),
            chunks == 0 ? 0 : (double)r.Sum(x => x.BelowMin) / chunks, chunks == 0 ? 0 : (double)r.Sum(x => x.AboveMax) / chunks);
    }
}
