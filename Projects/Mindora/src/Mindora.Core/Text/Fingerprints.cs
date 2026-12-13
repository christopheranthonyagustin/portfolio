using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mindora.Core.Text;

/// <summary>Hashes and normalized fingerprints used by the layered deduplication (SRS 8).</summary>
public static partial class Fingerprints
{
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));

    public static string Sha256File(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>
    /// Normalizes content so that formatting-only differences (line endings, whitespace, case,
    /// Markdown emphasis markers, Unicode compatibility forms, BOM) do not change the fingerprint.
    /// Words, numbers and punctuation inside words are kept, so meaning-changing edits still differ.
    /// </summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Normalize(NormalizationForm.FormKC).Replace("﻿", "");
        s = s.ToLowerInvariant();
        s = MarkdownNoise().Replace(s, " ");
        s = Whitespace().Replace(s, " ");
        return s.Trim();
    }

    /// <summary>Fingerprint of normalized content.</summary>
    public static string ContentFingerprint(string text) => Sha256(Normalize(text));

    /// <summary>Word tokens of normalized text.</summary>
    public static IReadOnlyList<string> Tokens(string text) =>
        WordToken().Matches(Normalize(text)).Select(m => m.Value).ToArray();

    /// <summary>Word k-shingles (default 3) as 64-bit hashes.</summary>
    public static HashSet<ulong> Shingles(string text, int k = 3)
    {
        var tokens = Tokens(text);
        var set = new HashSet<ulong>();
        if (tokens.Count == 0) return set;
        if (tokens.Count < k)
        {
            set.Add(Hash64(string.Join(' ', tokens)));
            return set;
        }
        for (var i = 0; i <= tokens.Count - k; i++)
            set.Add(Hash64(string.Join(' ', tokens.Skip(i).Take(k))));
        return set;
    }

    public static double Jaccard(HashSet<ulong> a, HashSet<ulong> b)
    {
        if (a.Count == 0 && b.Count == 0) return 1.0;
        if (a.Count == 0 || b.Count == 0) return 0.0;
        var (small, large) = a.Count <= b.Count ? (a, b) : (b, a);
        var inter = small.Count(large.Contains);
        return (double)inter / (a.Count + b.Count - inter);
    }

    /// <summary>64-bit SimHash over word shingles; cheap pre-filter for near-duplicate candidates.</summary>
    public static ulong SimHash(string text)
    {
        var shingles = Shingles(text, 2);
        if (shingles.Count == 0) return 0;
        Span<int> v = stackalloc int[64];
        foreach (var h in shingles)
            for (var i = 0; i < 64; i++)
                v[i] += ((h >> i) & 1) == 1 ? 1 : -1;
        ulong result = 0;
        for (var i = 0; i < 64; i++)
            if (v[i] > 0) result |= 1UL << i;
        return result;
    }

    /// <summary>Removes a leading YAML frontmatter block so stored raw text compares like-for-like with note bodies.</summary>
    public static string StripFrontmatter(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var m = Frontmatter().Match(text);
        return m.Success ? text[m.Length..] : text;
    }

    public static int HammingDistance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    /// <summary>Numbers, dates and versions in a text; used to spot conflicting near-duplicates.</summary>
    public static IReadOnlySet<string> Facts(string text) =>
        NumberLike().Matches(text).Select(m => m.Value.TrimEnd('.', ',')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Count of negation words, used to spot polarity conflicts in otherwise similar text.</summary>
    public static int NegationCount(string text) =>
        Negation().Matches(Normalize(text)).Count;

    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static ulong Hash64(string s)
    {
        // FNV-1a 64-bit: stable across processes (string.GetHashCode is randomized).
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }

    public static string Slug(string text, int max = 80)
    {
        var s = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        var slug = Whitespace().Replace(sb.ToString().Trim(), " ");
        if (slug.Length > max) slug = slug[..max].Trim();
        return slug.Length == 0 ? "untitled" : slug;
    }

    [GeneratedRegex(@"[*_~`>#|]+|\[\[|\]\]|(?<=\s)-{1,3}(?=\s)|^\s*[-+]\s", RegexOptions.Multiline)]
    private static partial Regex MarkdownNoise();

    [GeneratedRegex(@"\A\uFEFF?---\r?\n[\s\S]*?\r?\n---[ \t]*(?:\r?\n|\z)")]
    private static partial Regex Frontmatter();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\p{L}\p{N}](?:[\p{L}\p{N}'\-]|\.(?=[\p{L}\p{N}]))*")]
    private static partial Regex WordToken();

    // Numbers, versions (v2.3 → 2.3), dates and percentages; a letter prefix is allowed.
    [GeneratedRegex(@"(?<![\p{N}.,])\d+(?:[.,:/\-]\d+)*%?")]
    private static partial Regex NumberLike();

    [GeneratedRegex(@"\b(not|no|never|cannot|can't|don't|doesn't|isn't|aren't|won't|shouldn't|without)\b")]
    private static partial Regex Negation();
}
