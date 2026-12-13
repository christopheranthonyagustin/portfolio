using Mindora.Core.Model;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Vault;

namespace Mindora.Tests.Integration;

public class VaultDiscoveryTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public void Discovers_markdown_recursively_and_excludes_runtime_build_and_own_folders()
    {
        _env.WriteNote("README.md", "# Root");
        _env.WriteNote("Projects/A/notes/design.md", "# Design");
        _env.WriteNote("Projects/A/bin/Debug/generated.md", "# build output");
        _env.WriteNote("Projects/A/node_modules/pkg/README.md", "# dependency");
        _env.WriteNote(".obsidian/workspace.md", "x");
        _env.WriteNote(".git/info.md", "x");
        _env.WriteNote("Projects/Mindora/src/Mindora.Core/README.md", "own source");
        _env.WriteNote("Projects/Mindora/docs/SRS.md", "# Mindora docs are knowledge");
        _env.WriteNote("Knowledge/_Mindora Proposals/Proposal 0001.md", "pending proposal");
        _env.WriteNote("Projects/A/data.json", "{}");
        var files = _env.Get<VaultScanner>().Discover(_env.Vault, [".md"]).Select(f => f.RelativePath).OrderBy(x => x).ToList();
        Assert.Equal(["Projects/A/notes/design.md", "Projects/Mindora/docs/SRS.md", "README.md"], files);
    }

    [Fact]
    public void Discovers_vault_conventions()
    {
        _env.WriteNote("Projects/A/Design Notes.md", "---\ntags: [design]\nstatus: draft\n---\n# A\nSee [[B]]");
        _env.WriteNote("Projects/B/B.md", "# B");
        var c = _env.Get<VaultScanner>().DiscoverConventions(_env.Vault);
        Assert.Equal(2, c.TotalNotes);
        Assert.Equal(1, c.NotesWithFrontmatter);
        Assert.Contains("Projects", c.TopLevelFolders);
        Assert.Equal(1, c.FrontmatterKeys["status"]);
        Assert.Equal(1, c.Tags["design"]);
    }

    [Fact]
    public void Vault_paths_reject_traversal_absolute_and_device_paths()
    {
        var p = _env.Get<VaultPaths>();
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve("../outside.md"));
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve("Projects/../../outside.md"));
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve(@"C:\Windows\win.ini"));
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve("/etc/passwd"));
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve("notes/CON.md"));
        Assert.Throws<UnauthorizedAccessException>(() => p.Resolve("note.md:stream"));
        Assert.StartsWith(_env.Vault, p.Resolve("Knowledge/x.md"));
    }
}

public class IngestionPipelineTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private const string Design = """
        ---
        tags: [architecture]
        aliases: [Mindora Design]
        ---
        # Mindora Design

        Mindora stores its registry in SQLite and vectors in Qdrant. It links to [[Jarvis Home]].

        ## Queue

        The durable queue uses leases so that a crashed worker's jobs are retried after a restart.
        """;

    [Fact]
    public async Task Ingests_notes_with_provenance_graph_and_leaves_originals_byte_identical()
    {
        var path = _env.WriteNote("Projects/Mindora/Design.md", Design);
        _env.WriteNote("Projects/Jarvis Home/Jarvis Home.md", "# Jarvis Home\nHome automation project with voice control and TV power control.");
        var before = File.ReadAllBytes(path);
        var mtime = File.GetLastWriteTimeUtc(path);
        var s = await _env.Get<IngestionPipeline>().ScanAsync(default);
        Assert.Equal(2, s.Created);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(path));

        var store = _env.Get<Store>();
        var src = store.GetSourceByIdentity("file:projects/mindora/design.md")!;
        Assert.Equal("Mindora Design", src.Title);
        Assert.Equal(SourceStatus.Chunked, src.Status);
        var chunks = store.ChunksForSource(src.Id);
        Assert.Contains(chunks, c => c.Text.Contains("**Queue**") && c.Section == "Mindora Design" && c.ProvenanceJson.Contains("Design.md")); // small sections merged under parent heading
        Assert.Equal(Design, store.GetRawText(src.Id)); // raw text preserved verbatim (frontmatter included)
        Assert.Single(store.Neighbors([src.Id]), n => n.Via == "link");
        Assert.NotEmpty(store.LexicalSearch("crashed worker retried", 5));
    }

    [Fact]
    public async Task Re_ingesting_identical_content_creates_no_duplicates_and_does_no_work()
    {
        _env.WriteNote("a.md", Design);
        var p = _env.Get<IngestionPipeline>();
        await p.ScanAsync(default);
        var store = _env.Get<Store>();
        var stats1 = store.Stats();
        var s2 = await p.ScanAsync(default);
        var s3 = await p.ScanAsync(default);
        Assert.Equal(0, s2.Created + s2.Updated + s2.Linked);
        Assert.Equal(1, s3.Unchanged);
        var stats2 = store.Stats();
        Assert.Equal(stats1["sources"], stats2["sources"]);
        Assert.Equal(stats1["chunks"], stats2["chunks"]);
    }

    [Fact]
    public async Task Touched_but_unchanged_file_is_detected_by_hash()
    {
        var f = _env.WriteNote("a.md", Design);
        var p = _env.Get<IngestionPipeline>();
        await p.ScanAsync(default);
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(5));
        var s = await p.ScanAsync(default);
        Assert.Equal(1, s.Unchanged);
        Assert.Equal(0, s.Updated);
    }

    [Fact]
    public async Task Same_content_under_another_name_is_linked_not_duplicated()
    {
        _env.WriteNote("a.md", Design);
        _env.WriteNote("Archive/a copy.md", Design);
        var s = await _env.Get<IngestionPipeline>().ScanAsync(default);
        Assert.Equal(1, s.Created);
        Assert.Equal(1, s.Linked);
        var store = _env.Get<Store>();
        var copy = store.GetSourceByIdentity("file:archive/a copy.md")!;
        Assert.NotNull(copy.LinkedToSourceId);
        Assert.Empty(store.ChunksForSource(copy.Id));
        Assert.Contains(store.DedupDecisions(copy.Id), d => d.Action == "Link" && d.Reason.Contains("SHA-256"));
    }

    [Fact]
    public async Task Changed_note_becomes_new_version_with_history_and_only_its_chunks_change()
    {
        var f = _env.WriteNote("a.md", Design);
        _env.WriteNote("b.md", "# Other\nAn unrelated note about Shopify orders syncing into Lark every hour for alerts.");
        var p = _env.Get<IngestionPipeline>();
        await p.ScanAsync(default);
        var store = _env.Get<Store>();
        var b = store.GetSourceByIdentity("file:b.md")!;
        var bChunks = store.ChunksForSource(b.Id).Select(c => c.Id).ToList();
        File.WriteAllText(f, Design.Replace("Qdrant", "Qdrant 1.20"));
        var s = await p.ScanAsync(default);
        Assert.Equal(1, s.Updated);
        var a = store.GetSourceByIdentity("file:a.md")!;
        Assert.Equal(2, a.Version);
        Assert.Equal(1, store.CountVersions(a.Id));
        Assert.Equal(bChunks, store.ChunksForSource(b.Id).Select(c => c.Id).ToList()); // unaffected source untouched
    }

    [Fact]
    public async Task Renamed_file_keeps_knowledge_when_original_disappears()
    {
        var f = _env.WriteNote("old name.md", Design);
        var p = _env.Get<IngestionPipeline>();
        await p.ScanAsync(default);
        var store = _env.Get<Store>();
        var before = store.GetSourceByIdentity("file:old name.md")!;
        var chunkIds = store.ChunksForSource(before.Id).Select(c => c.Id).ToList();
        File.Move(f, Path.Combine(_env.Vault, "new name.md"));
        var s = await p.ScanAsync(default);
        // A rename keeps the source's identity (id, chunks, history): no missing source, no duplicate.
        Assert.Equal(0, s.Missing);
        Assert.Equal(1, s.Relocated);
        var renamed = store.GetSourceByIdentity("file:new name.md")!;
        Assert.Equal(before.Id, renamed.Id);
        Assert.Null(renamed.LinkedToSourceId);
        Assert.Equal(chunkIds, store.ChunksForSource(renamed.Id).Select(c => c.Id).ToList());
        Assert.Null(store.GetSourceByIdentity("file:old name.md"));
        Assert.NotEmpty(store.LexicalSearch("crashed worker", 5));
    }

    [Fact]
    public async Task Near_duplicate_notes_are_both_kept_with_merge_proposal()
    {
        // Realistic note length: a short heading edit plus one added sentence keeps shingle overlap above 0.8.
        var body = Design + "\n\n## Storage\n\nThe registry keeps every source version, its chunks and the dedup decisions so that a later scan can explain why a file was skipped, linked or re-indexed. Vectors are rebuilt from the registry when the collection is lost.\n";
        _env.WriteNote("a.md", body);
        _env.WriteNote("b.md", body.Replace("# Mindora Design", "# Mindora Design (draft)") + "\nAlso: nightly backups.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var store = _env.Get<Store>();
        Assert.Equal(2, store.ListSources().Count(s => s.LinkedToSourceId is null));
        Assert.Contains(store.DedupDecisions(), d => d.Action == "MergeProposal");
    }

    [Fact]
    public async Task Conflicting_versions_remain_traceable_and_disputed()
    {
        _env.WriteNote("release.md", "# Release\nThe Mindora release version is 1.4 and it ships on 2026-12-01 to the personal machine after tests pass.");
        _env.WriteNote("release-v2.md", "# Release\nThe Mindora release version is 1.5 and it ships on 2026-12-20 to the personal machine after tests pass.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var store = _env.Get<Store>();
        var conflict = store.DedupDecisions().Single(d => d.Action == "Conflict");
        Assert.NotNull(conflict.Related);
        Assert.Contains(store.ListSources(), s => s.EvidenceStatus == EvidenceStatus.Disputed);
    }

    [Fact]
    public async Task Generated_conversation_notes_are_not_reindexed_redundantly()
    {
        _env.WriteNote("Knowledge/Technical/x.md", "---\nmindora_id: \"conversation:chatgpt:abc\"\n---\n# X\ntranscript text that is already indexed from capture");
        var s = await _env.Get<IngestionPipeline>().ScanAsync(default);
        Assert.Equal(1, s.Linked);
        Assert.Equal(0, _env.Get<Store>().Stats()["chunks"]);
    }

    [Fact]
    public async Task Unsupported_and_failed_inputs_are_reported_honestly()
    {
        var p = _env.Get<IngestionPipeline>();
        var bin = Path.Combine(_env.Root, "file.xyz");
        File.WriteAllText(bin, "data");
        var r1 = await p.IngestFileAsync(bin, default);
        Assert.Equal(SourceStatus.Unsupported, r1.Status);
        var badPdf = Path.Combine(_env.Root, "broken.pdf");
        File.WriteAllText(badPdf, "this is not a pdf");
        var r2 = await p.IngestFileAsync(badPdf, default);
        Assert.Equal(SourceStatus.Failed, r2.Status);
        Assert.Contains("PDF", r2.Message);
        Assert.Empty(_env.Get<Store>().ChunksForSource(r2.SourceId!.Value));
    }
}
