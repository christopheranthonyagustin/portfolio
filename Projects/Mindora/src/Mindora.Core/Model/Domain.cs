namespace Mindora.Core.Model;

public enum SourceKind
{
    VaultNote,
    GeneratedNote,
    Document,
    Image,
    Audio,
    Video,
    WebPage,
    ConversationTurn
}

/// <summary>Pipeline status of a registered source (SRS 7). Stored as text.</summary>
public enum SourceStatus
{
    Registered,
    Extracted,
    Chunked,
    Indexed,
    Published,
    Skipped,
    Failed,
    Unsupported,
    /// <summary>The file disappeared; kept (and recoverable) during the retention period.</summary>
    Missing,
    /// <summary>Missing for longer than the retention period. History and audit are kept; it is no longer searchable.</summary>
    Deleted
}

/// <summary>Media/extraction availability status (SRS 6.4).</summary>
public enum MediaStatus
{
    Captured,
    Available,
    ReferencedOnly,
    Unavailable,
    Processing,
    Processed,
    Failed
}

/// <summary>Epistemic status (SRS 9).</summary>
public enum EvidenceStatus
{
    Verified,
    Corroborated,
    Unverified,
    Disputed,
    Incorrect,
    Outdated,
    Opinion,
    Hypothesis,
    AiGeneratedSuggestion
}

/// <summary>Deduplication outcome (SRS 8).</summary>
public enum DedupAction
{
    Create,
    Skip,
    Link,
    Update,
    UpdateProposal,
    MergeProposal,
    Conflict
}

public sealed record DedupDecision(DedupAction Action, string Reason, long? RelatedSourceId = null, double? Similarity = null, string Layer = "");

/// <summary>Provenance attached to every chunk (SRS 7).</summary>
public sealed record Provenance
{
    public string SourceUri { get; init; } = "";
    public string? FilePath { get; init; }
    public string? Url { get; init; }
    public string? ConversationId { get; init; }
    public string? Provider { get; init; }
    public int? Page { get; init; }
    public string? Sheet { get; init; }
    public string? Section { get; init; }
    public string? Timestamp { get; init; }
    public int? TurnIndex { get; init; }
}

/// <summary>A structural unit of extracted text (page, sheet, section, segment) before chunking.</summary>
public sealed record ExtractedSegment(string Text, string? Section = null, int? Page = null, string? Sheet = null, string? Timestamp = null);

public sealed record ExtractionResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string Extractor { get; init; } = "";
    public IReadOnlyList<ExtractedSegment> Segments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Urls { get; init; } = [];
    public MediaStatus MediaStatus { get; init; } = MediaStatus.Available;

    public string FullText => string.Join("\n\n", Segments.Select(s => s.Text));
    public static ExtractionResult Fail(string extractor, string error, MediaStatus status = MediaStatus.Failed) =>
        new() { Success = false, Error = error, Extractor = extractor, MediaStatus = status };
}

public sealed record ChunkDraft(string Text, string? Section, int? Page, string? Sheet, string? Timestamp, int Ordinal);

public sealed record RetrievedChunk
{
    public long ChunkId { get; init; }
    public long SourceId { get; init; }
    public string Text { get; init; } = "";
    public string SourceUri { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Section { get; init; }
    public int? Page { get; init; }
    public string? Sheet { get; init; }
    public SourceKind Kind { get; init; }
    public EvidenceStatus Status { get; init; } = EvidenceStatus.Unverified;
    public double Score { get; set; }
    public double? DenseScore { get; set; }
    public double? LexicalScore { get; set; }
    public string Retriever { get; set; } = "";
    /// <summary>Score after fusion, before reranking (diagnostics).</summary>
    public double? FusedScore { get; set; }
    /// <summary>1-based rank in the lexical / dense candidate list (diagnostics).</summary>
    public int? LexicalRank { get; set; }
    public int? DenseRank { get; set; }
    /// <summary>Near-identical passages hidden behind this result (backup copies, other exports): "chunk:ID (uri)".</summary>
    public IReadOnlyList<string>? AlsoIn { get; set; }

    public string CitationLabel
    {
        get
        {
            var loc = Page is not null ? $", p.{Page}" : Sheet is not null ? $", sheet {Sheet}" : Section is not null ? $" § {Section}" : "";
            return $"{Title}{loc}";
        }
    }
}
