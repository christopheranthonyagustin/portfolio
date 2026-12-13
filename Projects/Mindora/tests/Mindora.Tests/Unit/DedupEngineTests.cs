using Mindora.Core.Dedup;
using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Tests.Unit;

/// <summary>In-memory dedup index (unit-test fake) for exercising each deduplication layer in isolation.</summary>
internal sealed class MemoryIndex : IDedupIndex
{
    private readonly List<(SourceSnapshot Snap, string Text)> _items = [];

    public void Add(long id, string identity, string text, string? title = null)
    {
        var bytesHash = Fingerprints.Sha256(text);
        _items.Add((new SourceSnapshot(id, identity, bytesHash, Fingerprints.ContentFingerprint(text), Fingerprints.SimHash(text), title ?? identity, () => text), text));
    }

    public SourceSnapshot? FindByIdentity(string identity) => _items.FirstOrDefault(i => i.Snap.Identity == identity).Snap;
    public IEnumerable<SourceSnapshot> FindByContentHash(string h) => _items.Where(i => i.Snap.ContentHash == h).Select(i => i.Snap);
    public IEnumerable<SourceSnapshot> FindByFingerprint(string f) => _items.Where(i => i.Snap.Fingerprint == f).Select(i => i.Snap);
    public IEnumerable<SourceSnapshot> NearDuplicateCandidates(ulong simHash, string title, string identity) => _items.Select(i => i.Snap);
}

public class DedupEngineTests
{
    private static DedupCandidate Cand(string identity, string text, string? title = null) =>
        new(identity, Fingerprints.Sha256(text), Fingerprints.ContentFingerprint(text), text, title ?? identity);

    private const string Base =
        "Mindora uses SQLite for the source registry and Qdrant for vectors. The embedding model is BGE-M3 served by Ollama. " +
        "Ingestion is incremental and idempotent, with provenance on every chunk. Publishing follows the vault conventions.";

    [Fact]
    public void Exact_duplicate_same_identity_is_skipped()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:a.md", Base);
        var r = new DedupEngine().Decide(Cand("file:a.md", Base), idx);
        Assert.Equal(DedupAction.Skip, r.Primary.Action);
        Assert.False(r.ShouldProcess);
        Assert.Contains("identical", r.Primary.Reason);
    }

    [Fact]
    public void Renamed_copy_is_linked_by_hash()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:a.md", Base);
        var r = new DedupEngine().Decide(Cand("file:copy of a.md", Base), idx);
        Assert.Equal(DedupAction.Link, r.Primary.Action);
        Assert.Equal(1, r.Primary.RelatedSourceId);
        Assert.Equal("content-hash", r.Primary.Layer);
    }

    [Fact]
    public void Same_content_with_different_formatting_is_linked_by_fingerprint()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:a.md", Base);
        var r = new DedupEngine().Decide(Cand("file:b.md", Base.Replace(". ", ".\r\n\r\n").ToUpperInvariant()), idx);
        Assert.Equal(DedupAction.Link, r.Primary.Action);
        Assert.Equal("fingerprint", r.Primary.Layer);
    }

    [Fact]
    public void Repeated_conversation_turn_with_same_identity_is_skipped()
    {
        var idx = new MemoryIndex();
        var turn = "Use a durable queue with leases so a crashed worker's jobs are retried after restart.";
        idx.Add(7, "conv:chatgpt:abc:3:assistant", turn);
        var r = new DedupEngine().Decide(Cand("conv:chatgpt:abc:3:assistant", turn), idx);
        Assert.Equal(DedupAction.Skip, r.Primary.Action);
    }

    [Fact]
    public void Near_duplicate_creates_new_source_with_merge_proposal_never_destructive()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:a.md", Base);
        var revised = Base + " Backups run nightly.";
        var r = new DedupEngine().Decide(Cand("file:a-revised.md", revised), idx);
        Assert.Equal(DedupAction.Create, r.Primary.Action);
        Assert.True(r.ShouldProcess);
        var ann = Assert.Single(r.Annotations);
        Assert.Equal(DedupAction.MergeProposal, ann.Action);
        Assert.Contains("Merge proposed only", ann.Reason);
    }

    [Fact]
    public void Meaningfully_different_notes_are_not_flagged()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:a.md", Base);
        var other = "The Shopify tracker syncs orders to Lark every hour and alerts on failed payments through a webhook.";
        var r = new DedupEngine().Decide(Cand("file:shop.md", other), idx);
        Assert.Equal(DedupAction.Create, r.Primary.Action);
        Assert.Empty(r.Annotations);
    }

    [Fact]
    public void Conflicting_versions_are_flagged_and_both_kept()
    {
        var idx = new MemoryIndex();
        var v1 = Base + " The release version is 2.1 and it ships on 2026-12-01.";
        var v2 = Base + " The release version is 2.3 and it ships on 2026-12-15.";
        idx.Add(1, "file:release.md", v1);
        var r = new DedupEngine().Decide(Cand("file:release-copy.md", v2), idx);
        Assert.Equal(DedupAction.Create, r.Primary.Action);
        Assert.Contains(r.Annotations, a => a.Action == DedupAction.Conflict);
    }

    [Fact]
    public void Changed_content_of_same_source_is_a_new_version_and_conflicts_are_noted()
    {
        var idx = new MemoryIndex();
        idx.Add(1, "file:release.md", Base + " Version 2.1.");
        var r = new DedupEngine().Decide(Cand("file:release.md", Base + " Version 2.3."), idx);
        Assert.Equal(DedupAction.Update, r.Primary.Action);
        Assert.Contains("Previous version retained", r.Primary.Reason);
        Assert.Contains(r.Annotations, a => a.Action == DedupAction.Conflict);
    }

    [Fact]
    public void Pure_additions_are_not_conflicts()
    {
        Assert.False(DedupEngine.LooksConflicting("Uses SQLite 3.45.", "Uses SQLite 3.45. Added nightly backups at 02:00."));
        Assert.True(DedupEngine.LooksConflicting("Uses SQLite 3.45.", "Uses SQLite 3.46."));
        Assert.True(DedupEngine.LooksConflicting("We deploy on Fridays.", "We do not deploy on Fridays."));
    }

    [Fact]
    public void Semantic_similarity_only_produces_a_proposal()
    {
        var d = DedupEngine.SemanticCandidate(5, "file:x.md", 0.97, 0.92);
        Assert.NotNull(d);
        Assert.Equal(DedupAction.MergeProposal, d!.Action);
        Assert.Null(DedupEngine.SemanticCandidate(5, "file:x.md", 0.80, 0.92));
    }
}
