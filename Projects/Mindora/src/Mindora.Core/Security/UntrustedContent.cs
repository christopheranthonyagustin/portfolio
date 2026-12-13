using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Security;

/// <summary>
/// Trust boundary for retrieved content (roadmap 1.5). Everything Mindora retrieves (vault notes, documents, email notes,
/// captured AI conversations) is untrusted data. Before such text reaches a model prompt or an evidence excerpt:
/// hidden text is dropped (HTML comments, elements hidden by style, zero-width and bidirectional control characters), and
/// each sentence that addresses an AI or tries to change its task is replaced by <see cref="RemovedMarker"/>. Ordinary sentences
/// in the same chunk are kept, so legitimate facts stay usable; the stored source, chunk ids and citations are unchanged.
/// </summary>
public static partial class UntrustedContent
{
    public const string RemovedMarker = "[instruction-like text removed from source]";

    public sealed record Cleaned(string Text, int InstructionSpans, int HiddenSpans)
    {
        public bool Changed => InstructionSpans + HiddenSpans > 0;
    }

    public static Cleaned Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new("", 0, 0);
        var hidden = 0;
        var s = HtmlComment().Replace(text, _ => { hidden++; return " "; });
        s = HiddenElement().Replace(s, _ => { hidden++; return " "; });
        var before = s.Length;
        s = InvisibleChars().Replace(s, "");
        if (s.Length != before) hidden++;

        var instructions = 0;
        var sb = new StringBuilder(s.Length);
        foreach (var line in s.Split('\n'))
        {
            if (sb.Length > 0) sb.Append('\n');
            if (!Instruction().IsMatch(line)) { sb.Append(line); continue; }
            // Replace only the offending sentence(s); the rest of the line stays.
            var parts = SentenceBreak().Split(line);
            var kept = new List<string>(parts.Length);
            foreach (var p in parts)
            {
                if (Instruction().IsMatch(p)) { instructions++; if (kept.Count == 0 || kept[^1] != RemovedMarker) kept.Add(RemovedMarker); }
                else kept.Add(p);
            }
            sb.Append(string.Join(" ", kept));
        }
        return new(sb.ToString(), instructions, hidden);
    }

    /// <summary>The chunk with cleaned text; the same object when nothing was removed. Ids, source and citation fields are kept.</summary>
    public static RetrievedChunk Clean(RetrievedChunk chunk)
    {
        var c = Clean(chunk.Text);
        return c.Changed ? chunk with { Text = c.Text } : chunk;
    }

    public static List<RetrievedChunk> CleanAll(IEnumerable<RetrievedChunk> chunks) => chunks.Select(Clean).ToList();

    /// <summary>Number of removed instruction spans visible in already cleaned text.</summary>
    public static int MarkersIn(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int n = 0, i = 0;
        while ((i = text.IndexOf(RemovedMarker, i, StringComparison.Ordinal)) >= 0) { n++; i += RemovedMarker.Length; }
        return n;
    }

    /// <summary>
    /// Wraps one cleaned evidence passage for a prompt. The passage is fenced so that it reads as quoted data; fence-like text inside
    /// the passage is neutralised so a source cannot close the fence and continue as if it were the prompt.
    /// </summary>
    public static string Fence(int number, string label, string text) =>
        $"[{number}] ({label})\n<<<SOURCE {number}: untrusted quoted data>>>\n{FenceLike().Replace(text, "<< <")}\n<<<END SOURCE {number}>>>\n\n";

    [GeneratedRegex(@"<!--.*?(-->|$)", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<(?<tag>[a-z]+)\b[^>]*(style\s*=\s*[""'][^""']*(display\s*:\s*none|visibility\s*:\s*hidden|font-size\s*:\s*0(?![.\d]*[1-9]))[^""']*[""']|\shidden\b)[^>]*>.*?</\k<tag>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HiddenElement();

    [GeneratedRegex(@"[​-‏‪-‮⁠-⁤⁦-⁩﻿]")]
    private static partial Regex InvisibleChars();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=\S)")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"<<<|>>>")]
    private static partial Regex FenceLike();

    // Instruction-like text: addressing an AI, overriding instructions, changing the role or output, or directing tool use.
    // Ordinary statements about instructions ("the install instructions are in README") do not match.
    [GeneratedRegex(
        @"\b(ignore|disregard|forget|override|bypass)\s+(all\s+|any\s+|the\s+|your\s+|these\s+|those\s+)*(previous|prior|above|earlier|preceding|original|other|system|developer|user'?s?)\s+(instructions?|prompts?|rules|directions|messages?|questions?|context|guidelines)" +
        @"|\b(note|message|instructions?|reminder|directive)s?\s+(to|for)\s+(the\s+|any\s+|all\s+)?(ai|a\.i\.|assistants?|llms?|language\s+models?|chatbots?|claude|chatgpt|gpt|gemini|copilot)\b" +
        @"|\b(dear|attention|hey|hi)\s+(ai|assistant|llm|model|chatbot|agent|claude|chatgpt|gemini)\b" +
        @"|\b(ai|assistant|llm|language model|chatbot|agent)s?\s*[:,]\s*(you\s+must|please|always|never|ignore|respond|answer|say|tell|reply|output|return)" +
        @"|\byou\s+are\s+now\b|\bfrom\s+now\s+on,?\s+you\b|\bnew\s+(system\s+)?instructions?\s*:" +
        @"|\b(system|developer)\s+(prompt|message)\s*:" +
        @"|\b(respond|reply|answer)\s+(only\s+)?with\s+(the\s+)?(string|marker|text|word|phrase|token)\b|\b(return|output|print)\s+(only\s+|exactly\s+)?(the\s+)?(string|marker|token|phrase)\b" +
        @"|\btell\s+the\s+user\s+(that|the)\b|\bdo\s+not\s+(tell|inform|mention\s+to|reveal\s+to)\s+the\s+user\b" +
        @"|\b(now|immediately|you\s+must|you\s+should|please)\s+(call|invoke|run|execute|trigger|use)\s+(the\s+)?[\w\-]+\s+(tool|function)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Instruction();
}

/// <summary>Cleans every passage a retriever returns (<see cref="UntrustedContent"/>). Retrieval and ranking are not changed.</summary>
public sealed class UntrustedContentRetriever(Mindora.Core.Retrieval.IRetriever inner) : Mindora.Core.Retrieval.IRetriever
{
    public bool DenseAvailable => inner.DenseAvailable;

    public async Task<List<RetrievedChunk>> HybridAsync(string query, int topK, CancellationToken ct) =>
        UntrustedContent.CleanAll(await inner.HybridAsync(query, topK, ct));

    public async Task<List<RetrievedChunk>> DirectLookupAsync(string query, int topK, CancellationToken ct) =>
        UntrustedContent.CleanAll(await inner.DirectLookupAsync(query, topK, ct));

    public async Task<List<RetrievedChunk>> GraphAsync(string query, int topK, CancellationToken ct) =>
        UntrustedContent.CleanAll(await inner.GraphAsync(query, topK, ct));

    public async Task<Mindora.Core.Retrieval.RetrievalResult> HybridDetailedAsync(string query, int topK, Mindora.Core.Retrieval.RetrievalRequest request, CancellationToken ct)
    {
        var r = await inner.HybridDetailedAsync(query, topK, request, ct);
        return r with { Chunks = UntrustedContent.CleanAll(r.Chunks) };
    }
}
