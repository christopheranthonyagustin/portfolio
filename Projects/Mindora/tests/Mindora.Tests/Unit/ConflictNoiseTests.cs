using Mindora.Core.Model;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

/// <summary>Answer-time conflict notes come from the sources, not from Mindora's own record notes. Synthetic data.</summary>
public class ConflictNoiseTests
{
    private static RetrievedChunk C(long id, string title, string text, SourceKind kind) =>
        new() { ChunkId = id, SourceId = id, Title = title, Text = text, Kind = kind };

    [Fact]
    public void Two_sources_that_disagree_are_a_conflict_but_a_record_note_beside_a_source_is_not()
    {
        const string a = "I completed the Kubernetes Fundamentals certification from The Linux Foundation on 2026-11-30.";
        const string b = "I completed the Kubernetes Fundamentals certification from The Linux Foundation on 2025-11-30.";
        Assert.Single(QueryEngine.FindConflicts([C(1, "Kubernetes certificate", a, SourceKind.VaultNote), C(2, "Kubernetes certificate correction", b, SourceKind.VaultNote)]));
        Assert.Empty(QueryEngine.FindConflicts([C(1, "Kubernetes certificate", a, SourceKind.VaultNote), C(3, "Kubernetes Fundamentals certification", b, SourceKind.GeneratedNote)]));
    }
}
