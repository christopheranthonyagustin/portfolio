using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Retrieval;

/// <summary>
/// Live operational questions (remediation 2026-12-14, P7B): "What are the current embedding and local chat models reported
/// by Mindora's live health status?" was answered from AI-Assistant project notes, because ordinary retrieval can only find
/// what someone once wrote down. A question about Mindora's own running state (health, configured models, vector store,
/// counts, receiver) is answered from a direct reading of the health check instead, placed first in the evidence and
/// labelled as a live reading. A question about history or design ("why was Qdrant chosen") is not live and keeps the
/// ordinary path.
/// </summary>
public static partial class RuntimeStatus
{
    /// <summary>The source identity of the live reading; it has no chunk in the index.</summary>
    public const string SourceUri = "runtime:health";
    public const long ChunkId = -1;

    /// <summary>The question asks about Mindora's current running state.</summary>
    public static bool IsLiveQuestion(string query) =>
        LiveCue().IsMatch(query) && Component().IsMatch(query) && !HistoryCue().IsMatch(query);

    /// <summary>The live reading as an evidence passage. <paramref name="lines"/> are "name: value" health lines.</summary>
    public static RetrievedChunk Passage(IEnumerable<string> lines, DateTimeOffset readAt) => new()
    {
        ChunkId = ChunkId, SourceId = ChunkId, SourceUri = SourceUri, Kind = SourceKind.Document, Status = EvidenceStatus.Unverified,
        Title = $"Mindora live health status (read directly at {readAt.UtcDateTime:yyyy-MM-ddTHH:mm}Z, not from notes)",
        Text = "Mindora live health status, read directly from the running configuration and services. " + string.Join(" ", lines.Select(l => l.TrimEnd('.') + ".")),
        Score = 1.0, Retriever = "runtime"
    };

    [GeneratedRegex(@"\b(live|right now|currently|at the moment|running|reported|report(s|ing)? by|health( status| check)?|status of|is .* (up|down|running|reachable)|configured (now|in production)|in use now|today)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LiveCue();
    [GeneratedRegex(@"\b(health|status|embedding( model)?s?|chat models?|local (chat )?models?|llm|models?|qdrant|ollama|vector(s| store| database)?|receiver|chunks|sources|database|disk)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Component();
    [GeneratedRegex(@"\b(why|history|historical|originally|previously|used to|was chosen|decided|decision|adr|roadmap|plan(ned)?|before release|in release)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HistoryCue();
}
