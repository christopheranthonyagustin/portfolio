using Mindora.Core.Model;

namespace Mindora.Core;

/// <summary>Modular loader for one family of formats (SRS 6.3/6.4).</summary>
public interface IExtractor
{
    string Name { get; }
    IReadOnlyCollection<string> Extensions { get; }
    SourceKind Kind { get; }
    Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct);
}

/// <summary>Image-to-text capability (OCR / visual description). Reuse point for an external implementation.</summary>
public interface IImageToText
{
    string Name { get; }
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<ExtractionResult> ExtractAsync(string imagePath, CancellationToken ct);
}

public interface ITranscriber
{
    string Name { get; }
    bool IsAvailable { get; }
    Task<ExtractionResult> TranscribeAsync(string mediaPath, CancellationToken ct);
}

public interface IEmbeddingProvider
{
    string Model { get; }
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);
    /// <summary>Identifies the exact model build and settings (name, digest, quantization, truncation); null when unknown.
    /// A change means stored vectors are no longer comparable with new ones.</summary>
    Task<string?> DescribeAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}

public sealed record VectorHit(long ChunkId, double Score);

public interface IVectorStore
{
    string Name { get; }
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task EnsureCollectionAsync(int dimension, CancellationToken ct);
    Task UpsertAsync(IReadOnlyList<(long ChunkId, long SourceId, float[] Vector)> points, CancellationToken ct);
    Task DeleteAsync(IReadOnlyCollection<long> chunkIds, CancellationToken ct);
    Task<IReadOnlyList<VectorHit>> SearchAsync(float[] vector, int limit, CancellationToken ct);
    Task<long> CountAsync(CancellationToken ct);
    /// <summary>Removes every vector (used for a controlled re-embedding after an incompatible model change).</summary>
    Task DropAllAsync(CancellationToken ct);
}

/// <summary>Optional local LLM (Ollama chat). Used for planning, grounded answers and classification; always optional.</summary>
public interface IChatModel
{
    string Model { get; }
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<string> CompleteAsync(string system, string prompt, CancellationToken ct, int maxTokens = 700);
}

/// <summary>A chat model that can be asked for a JSON object (constrained decoding), optionally with another local model.</summary>
public interface IJsonChatModel
{
    Task<string> CompleteJsonAsync(string system, string prompt, CancellationToken ct, int maxTokens = 1500, string? model = null);
}
