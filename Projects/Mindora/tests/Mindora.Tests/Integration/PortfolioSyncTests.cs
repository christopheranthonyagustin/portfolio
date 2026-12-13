using Mindora.App;
using Mindora.Core.Model;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Sync;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Integration;

/// <summary>
/// Acceptance tests for continuous portfolio monitoring, synchronization and reconciliation (SRS 16, PS-01..PS-17).
/// Every test runs against a real temporary vault on disk, the real SQLite/FTS store, the real pipeline, and the
/// in-memory vector store with the deterministic fake embedder.
/// </summary>
public class PortfolioSyncTests : IDisposable
{
    private readonly TestEnv _env = new(c => c["Mindora:Sync:DebounceMilliseconds"] = "0");
    public void Dispose() => _env.Dispose();

    private PortfolioSync Sync => _env.Get<PortfolioSync>();
    private Store Store => _env.Get<Store>();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', '\\'));

    [Fact] // PS-01
    public async Task PS01_new_and_nested_folders_are_detected_by_reconciliation_and_by_the_watcher()
    {
        await Sync.ReconcileAsync(default);
        _env.WriteNote("Projects/Alpha/Docs/Deep/Design.md", Note("Alpha deep design", marker: "nestedmarker"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Created);
        Assert.Equal(SourceStatus.Indexed, Source(_env, V("Projects/Alpha/Docs/Deep/Design.md")).Status);
        Assert.True(Searchable(_env, "nestedmarker"));

        // Real file system watcher: a new folder tree created while Mindora runs.
        var watcher = _env.Get<PortfolioWatcher>();
        watcher.Start();
        Assert.True(watcher.Running);
        Directory.CreateDirectory(V("Projects/Beta/Sub/Inner"));
        File.WriteAllText(V("Projects/Beta/Sub/Inner/Plan.md"), Note("Beta inner plan", marker: "watchermarker"));
        WatchBatch? batch = null;
        for (var i = 0; i < 50 && batch is null; i++) { await Task.Delay(100); batch = watcher.Drain(); }
        watcher.Stop();
        Assert.NotNull(batch);
        var inc = await Sync.SyncPathsAsync(batch!.Paths, default);
        Assert.Equal(1, inc.Scan.Created);
        Assert.True(Searchable(_env, "watchermarker"));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-02
    public async Task PS02_new_file_is_registered_extracted_indexed_and_searchable()
    {
        await Sync.ReconcileAsync(default);
        var f = _env.WriteNote("Notes/Fresh.md", Note("Fresh topic", marker: "freshmarker"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Created);
        var s = Source(_env, f);
        Assert.Equal(SourceStatus.Indexed, s.Status);
        Assert.NotEmpty(ChunkIds(_env, s.Id));
        Assert.All(ChunkIds(_env, s.Id), id => Assert.Contains(id, _env.Vectors.PointIds));
        var reg = Store.Rows("SELECT first_seen_at, last_seen_at, last_extracted_at, last_indexed_at, file_created_at FROM sources WHERE id=$i",
            r => Enumerable.Range(0, 5).Select(i => r.IsDBNull(i) ? null : r.GetString(i)).ToArray(), ("$i", s.Id)).Single();
        Assert.All(reg, Assert.NotNull);
        Assert.True(Searchable(_env, "freshmarker"));
    }

    [Fact] // PS-03
    public async Task PS03_modification_creates_a_new_version_and_updates_the_index()
    {
        var f = _env.WriteNote("Notes/Spec.md", Note("Spec", marker: "oldmarker"));
        await Sync.ReconcileAsync(default);
        File.WriteAllText(f, Note("Spec", marker: "newmarker"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Updated);
        var s = Source(_env, f);
        Assert.Equal(2, s.Version);
        Assert.Equal(1, Store.CountVersions(s.Id));
        Assert.True(Searchable(_env, "newmarker"));
        Assert.False(Searchable(_env, "oldmarker"));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-04
    public async Task PS04_fingerprint_changes_are_detected_and_timestamp_only_changes_do_no_work()
    {
        var f = _env.WriteNote("Notes/Data.md", Note("Data"));
        await Sync.ReconcileAsync(default);
        var s1 = Source(_env, f);
        var embedded = _env.Embedder.TextsEmbedded;

        // Touched (timestamp only): hash compared, nothing reprocessed, no new version.
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(5));
        var touch = await Sync.ReconcileAsync(default);
        Assert.Equal(0, touch.Scan.Updated);
        Assert.Equal(s1.Version, Source(_env, f).Version);

        // Replaced with a different document under the same name: new fingerprint, new version, old one kept.
        File.WriteAllText(f, Note("Completely different replacement"));
        var replaced = await Sync.ReconcileAsync(default);
        Assert.Equal(1, replaced.Scan.Updated);
        var s2 = Source(_env, f);
        Assert.Equal(s1.Id, s2.Id);
        Assert.NotEqual(s1.ContentHash, s2.ContentHash);
        Assert.NotEqual(s1.Fingerprint, s2.Fingerprint);
        Assert.Equal(Fingerprints.Sha256File(f), s2.ContentHash);
        Assert.Equal(1, Store.CountVersions(s2.Id));
        Assert.True(_env.Embedder.TextsEmbedded > embedded);
    }

    [Fact] // PS-05
    public async Task PS05_rename_keeps_identity_history_and_vectors_without_reprocessing()
    {
        var f = _env.WriteNote("Notes/Old Name.md", Note("Renamable"));
        await Sync.ReconcileAsync(default);
        var before = Source(_env, f);
        var chunks = ChunkIds(_env, before.Id);
        var embedded = _env.Embedder.TextsEmbedded;
        File.Move(f, V("Notes/New Name.md"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Relocated);
        Assert.Equal(0, run.Scan.Missing + run.Scan.Created);
        var after = Source(_env, V("Notes/New Name.md"));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(chunks, ChunkIds(_env, after.Id));
        Assert.Equal(embedded, _env.Embedder.TextsEmbedded);
        Assert.Equal("Renamable", after.Title); // the title comes from the note's heading, not its file name
        Assert.Contains(Store.PathHistory(after.Id), h => h.Reason == "renamed" && h.OldPath!.EndsWith("Old Name.md"));
        Assert.Single(Store.ListSources(), s => s.Fingerprint == after.Fingerprint);
    }

    [Fact] // PS-06
    public async Task PS06_move_between_subfolders_keeps_identity_and_updates_provenance()
    {
        var f = _env.WriteNote("Projects/A/Notes/Topic.md", Note("Movable topic"));
        await Sync.ReconcileAsync(default);
        var before = Source(_env, f);
        var embedded = _env.Embedder.TextsEmbedded;
        Directory.CreateDirectory(V("Projects/B/Archive"));
        File.Move(f, V("Projects/B/Archive/Topic.md"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Relocated);
        var after = Source(_env, V("Projects/B/Archive/Topic.md"));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(embedded, _env.Embedder.TextsEmbedded);
        Assert.Contains(Store.PathHistory(after.Id), h => h.Reason == "moved");
        Assert.All(Store.ChunksForSource(after.Id), c => Assert.Contains("Projects\\\\B\\\\Archive", c.ProvenanceJson));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-07
    public async Task PS07_folder_rename_relocates_every_file_inside_it()
    {
        for (var i = 1; i <= 3; i++) _env.WriteNote($"Projects/Old Folder/Sub/N{i}.md", Note("Folder item " + i));
        await Sync.ReconcileAsync(default);
        var ids = Enumerable.Range(1, 3).Select(i => Source(_env, V($"Projects/Old Folder/Sub/N{i}.md")).Id).ToList();
        Directory.Move(V("Projects/Old Folder"), V("Projects/New Folder"));
        // The watcher reports a folder rename as old path + new path.
        var run = await Sync.SyncPathsAsync([V("Projects/Old Folder"), V("Projects/New Folder")], default);
        Assert.Equal(3, run.Scan.Relocated);
        Assert.Equal(0, run.Scan.Missing);
        Assert.Equal(ids, Enumerable.Range(1, 3).Select(i => Source(_env, V($"Projects/New Folder/Sub/N{i}.md")).Id).ToList());
        var again = await Sync.ReconcileAsync(default);
        Assert.Equal(0, again.Scan.Created + again.Scan.Updated + again.Scan.Relocated + again.Scan.Missing);
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-08
    public async Task PS08_deletion_marks_the_source_missing_and_removes_it_from_all_indexes()
    {
        var f = _env.WriteNote("Notes/Gone.md", Note("Gone soon", marker: "gonemarker"));
        await Sync.ReconcileAsync(default);
        var s = Source(_env, f);
        var chunks = ChunkIds(_env, s.Id);
        Assert.All(chunks, id => Assert.Contains(id, _env.Vectors.PointIds));
        File.Delete(f);
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Missing);
        var after = Store.GetSource(s.Id)!;
        Assert.Equal(SourceStatus.Missing, after.Status);
        Assert.NotNull(Store.MissingSince(s.Id));
        Assert.Empty(ChunkIds(_env, s.Id));
        Assert.False(Searchable(_env, "gonemarker"));
        Assert.All(chunks, id => Assert.DoesNotContain(id, _env.Vectors.PointIds));
        Assert.NotNull(Store.GetRawText(s.Id)); // recoverable during the retention period
        var report = _env.Get<SyncReport>().Build();
        Assert.Equal(1, report.Sections.Single(x => x.Name == "Missing sources").Count);
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-09
    public async Task PS09_restored_file_is_the_same_source_again_in_place_or_elsewhere()
    {
        var content = Note("Restorable", marker: "restoremarker");
        var f = _env.WriteNote("Notes/Restore.md", content);
        await Sync.ReconcileAsync(default);
        var id = Source(_env, f).Id;
        File.Delete(f);
        await Sync.ReconcileAsync(default);

        File.WriteAllText(f, content); // restored from the recycle bin
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Restored);
        var back = Source(_env, f);
        Assert.Equal(id, back.Id);
        Assert.Equal(SourceStatus.Indexed, back.Status);
        Assert.Null(Store.MissingSince(id));
        Assert.True(Searchable(_env, "restoremarker"));

        File.Delete(f);
        await Sync.ReconcileAsync(default);
        _env.WriteNote("Archive/Restore.md", content); // restored somewhere else
        var moved = await Sync.ReconcileAsync(default);
        Assert.Equal(1, moved.Scan.Relocated);
        Assert.Equal(id, Source(_env, V("Archive/Restore.md")).Id);
        Assert.Contains(Store.PathHistory(id), h => h.Reason.Contains("restored at a new location"));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-10
    public async Task PS10_obsidian_links_and_provenance_follow_a_moved_note()
    {
        _env.WriteNote("Notes/Target.md", Note("Target"));
        var userNote = _env.WriteNote("Notes/Linker.md", "# Linker\n\nSee [[Notes/Target|the target]] and [[Target]] for the details of the design decision.\n");
        // A Mindora-generated note in the knowledge folder linking by path.
        var gen = _env.WriteNote("Knowledge/Summaries/Gen.md", "---\nmindora_id: \"proposal-gen1\"\n---\n# Gen\n\nBuilt from [[Notes/Target]].\n");
        await Sync.ReconcileAsync(default);
        Store.UpsertArtifact("proposal-gen1", "Summary", "Gen", "Knowledge/Summaries/Gen.md", Fingerprints.Sha256(File.ReadAllText(gen)), "fp");
        var userBefore = File.ReadAllText(userNote);

        Directory.CreateDirectory(V("Archive"));
        File.Move(V("Notes/Target.md"), V("Archive/Target.md"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Relocated);

        // Generated note: path link rewritten automatically (bare name still resolves, untouched).
        Assert.Contains("[[Archive/Target]]", File.ReadAllText(gen));
        Assert.Equal(1, run.LinkNotesUpdated);
        // Your own note: never rewritten silently; a proposal holds the fix.
        Assert.Equal(userBefore, File.ReadAllText(userNote));
        Assert.Equal(1, run.LinkNotesProposed);
        var proposal = _env.Get<VaultWriter>().ListProposals().Single(p => p.Kind == "link-update");
        Assert.Contains("[[Archive/Target|the target]]", proposal.ProposedContent);
        Assert.Contains("[[Target]]", proposal.ProposedContent);
        // Provenance of the moved note's chunks points at the new path.
        var moved = Source(_env, V("Archive/Target.md"));
        Assert.All(Store.ChunksForSource(moved.Id), c => Assert.Contains("Archive", c.ProvenanceJson));
        // Mindora's own link fix is not mistaken for your edit.
        Assert.Equal(Fingerprints.Sha256(File.ReadAllText(gen)), Store.GetArtifactByKey("proposal-gen1")!.ContentHash);
    }

    [Fact] // PS-11
    public async Task PS11_only_changed_content_is_reprocessed()
    {
        var f = _env.WriteNote("Notes/Big.md", Note("Big", sections: 4));
        var other = _env.WriteNote("Notes/Other.md", Note("Other"));
        await Sync.ReconcileAsync(default);
        var s = Source(_env, f);
        var before = Store.ChunksForSource(s.Id);
        Assert.True(before.Count >= 3, $"expected several chunks, got {before.Count}");
        var otherChunks = ChunkIds(_env, Source(_env, other).Id);
        var embedded = _env.Embedder.TextsEmbedded;

        // Change one section only.
        var text = File.ReadAllText(f);
        var section3 = Prose("Big|3", 170);
        File.WriteAllText(f, text.Replace(section3, Prose("Big changed|3", 170)));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Updated);
        var after = Store.ChunksForSource(s.Id);
        var kept = after.Select(c => c.Id).Intersect(before.Select(c => c.Id)).Count();
        var reEmbedded = _env.Embedder.TextsEmbedded - embedded;
        Assert.True(kept >= before.Count - 1, $"kept {kept} of {before.Count}");
        Assert.InRange(reEmbedded, 1, 1);
        Assert.Equal(otherChunks, ChunkIds(_env, Source(_env, other).Id));
        Assert.Contains(Store.RecentAudit(20, "chunks.diff"), a => a.Detail.Contains("\"removed\":1"));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-12
    public async Task PS12_offline_changes_are_reconciled_on_the_next_start()
    {
        var keep = _env.WriteNote("Notes/Keep.md", Note("Keep"));
        var edit = _env.WriteNote("Notes/Edit.md", Note("Edit", marker: "beforeoffline"));
        var ren = _env.WriteNote("Notes/Rename.md", Note("Rename"));
        var del = _env.WriteNote("Notes/Delete.md", Note("Delete"));
        await Sync.ReconcileAsync(default);

        // Mindora is not running: changes happen with no watcher and no scan.
        File.WriteAllText(edit, Note("Edit", marker: "afteroffline"));
        File.Move(ren, V("Notes/Renamed Offline.md"));
        File.Delete(del);
        _env.WriteNote("Notes/Added Offline.md", Note("Added offline"));

        // Restart: the worker's first job is a reconciliation (queued like the worker does, run by the job processor).
        Store.Enqueue("scan", "scan:vault", new { });
        var jobs = await _env.Get<JobProcessor>().RunReadyAsync(default);
        Assert.Equal(1, jobs);
        Assert.Equal(SourceStatus.Missing, Store.ListSources().Single(s => s.Path == del).Status);
        Assert.Equal(2, Source(_env, edit).Version);
        var renamed = Source(_env, V("Notes/Renamed Offline.md"));
        Assert.EndsWith("Rename.md", Store.PathHistory(renamed.Id).Single().OldPath);
        Assert.Equal(SourceStatus.Indexed, Source(_env, V("Notes/Added Offline.md")).Status);
        Assert.Equal(SourceStatus.Indexed, Source(_env, keep).Status);
        Assert.True(Searchable(_env, "afteroffline"));
        Assert.Equal("done", Store.Rows("SELECT status FROM jobs WHERE dedupe_key='scan:vault'", r => r.GetString(0)).Single());
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-13
    public async Task PS13_watcher_overflow_triggers_a_full_reconciliation_that_finds_unreported_changes()
    {
        await Sync.ReconcileAsync(default);
        var watcher = _env.Get<PortfolioWatcher>();
        var reported = _env.WriteNote("Notes/Reported.md", Note("Reported"));
        watcher.Raise(reported);
        // These changes were never reported: the watcher's buffer overflowed.
        _env.WriteNote("Notes/Lost1.md", Note("Lost one"));
        _env.WriteNote("Deep/Lost2.md", Note("Lost two"));
        watcher.SimulateOverflow();

        var batch = watcher.Drain(force: true)!;
        Assert.True(batch.Overflow);
        Assert.NotNull(Store.GetSetting("watcher.last_overflow"));
        // Worker rule: overflow → full reconciliation job.
        Store.Enqueue("scan", "scan:vault:overflow", new { reason = "watcher overflow" });
        await _env.Get<JobProcessor>().RunReadyAsync(default);
        foreach (var rel in new[] { "Notes/Reported.md", "Notes/Lost1.md", "Deep/Lost2.md" })
            Assert.Equal(SourceStatus.Indexed, Source(_env, V(rel)).Status);
        Assert.Contains(Store.RecentAudit(50, "watcher.overflow"), a => a.Event == "watcher.overflow");
        Assert.Null(watcher.Drain(force: true));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-14
    public async Task PS14_removed_content_leaves_no_stale_vectors_or_lexical_entries()
    {
        var f = _env.WriteNote("Notes/Shrink.md", Note("Shrink", sections: 3) + "\n## Obsolete part\n\n" + Prose("obsolete", 170) + " stalemarker.\n");
        await Sync.ReconcileAsync(default);
        var s = Source(_env, f);
        var stale = Store.ChunksForSource(s.Id).Where(c => c.Text.Contains("stalemarker")).Select(c => c.Id).ToList();
        Assert.NotEmpty(stale);
        Assert.All(stale, id => Assert.Contains(id, _env.Vectors.PointIds));

        File.WriteAllText(f, Note("Shrink", sections: 3));
        await Sync.ReconcileAsync(default);
        Assert.False(Searchable(_env, "stalemarker"));
        Assert.All(stale, id => Assert.DoesNotContain(id, _env.Vectors.PointIds));
        Assert.Empty(Store.Rows("SELECT rowid FROM chunks_fts WHERE rowid IN (" + string.Join(",", stale) + ")", r => r.GetInt64(0)));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-15
    public async Task PS15_repeated_scans_are_idempotent()
    {
        _env.WriteNote("Notes/One.md", Note("One"));
        _env.WriteNote("Projects/X/Two.md", Note("Two"));
        SyncTestKit.Pdf(V("Projects/X/Spec.pdf"), "Spec for idempotence");
        await Sync.ReconcileAsync(default);
        await Sync.ReconcileAsync(default); // registers the document note published by the first pass
        var snapshot = Snapshot();
        var embedded = _env.Embedder.TextsEmbedded;
        for (var i = 0; i < 3; i++)
        {
            var run = await Sync.ReconcileAsync(default);
            Assert.Equal(0, run.Scan.Created + run.Scan.Updated + run.Scan.Relocated + run.Scan.Restored + run.Scan.Missing + run.Scan.Linked);
            Assert.Equal(0, run.DocumentsPublished + run.LinkNotesUpdated + run.LinkNotesProposed);
        }
        Assert.Equal(embedded, _env.Embedder.TextsEmbedded);
        Assert.Equal(snapshot, Snapshot());
        AssertIndexesConsistent(_env);
    }

    private string Snapshot() => string.Join("\n",
        Store.Rows("SELECT id, identity, version, content_hash, status FROM sources ORDER BY id", r => $"{r.GetInt64(0)} {r.GetString(1)} {r.GetInt32(2)} {r.GetString(3)} {r.GetString(4)}")
            .Concat(Store.Rows("SELECT id, chunk_hash FROM chunks ORDER BY id", r => $"c{r.GetInt64(0)} {r.GetString(1)}"))
            .Concat(Store.Rows("SELECT canonical_key, content_hash, status FROM artifacts ORDER BY id", r => $"a {r.GetString(0)} {r.GetString(1)} {r.GetString(2)}"))
            .Concat(Store.Rows("SELECT COUNT(*) FROM source_versions", r => "v" + r.GetInt64(0)))
            .Concat(Directory.EnumerateFiles(_env.Vault, "*", SearchOption.AllDirectories).Order().Select(p => p + " " + Fingerprints.Sha256File(p))));

    [Fact] // PS-16
    public async Task PS16_concurrent_and_repeated_events_never_create_duplicates()
    {
        await Sync.ReconcileAsync(default);
        var f = _env.WriteNote("Notes/Hot.md", Note("Hot"));
        var watcher = _env.Get<PortfolioWatcher>();
        for (var i = 0; i < 25; i++) watcher.Raise(f);              // editors save many times
        watcher.Raise(V("Notes"));                                   // folder notification too
        var batch = watcher.Drain(force: true)!;
        Assert.Equal(2, batch.Paths.Count);

        // The same change processed several times at once (watcher job + scheduled scan + manual scan).
        await Task.WhenAll(
            Sync.SyncPathsAsync(batch.Paths, default),
            Sync.SyncPathsAsync([f], default),
            Sync.ReconcileAsync(default),
            Sync.SyncPathsAsync([f, f, f], default));
        Assert.Single(Store.ListSources(), s => s.Path == f);
        var s = Source(_env, f);
        Assert.Equal(1, s.Version);
        Assert.Equal(0, Store.CountVersions(s.Id));
        Assert.Equal(Store.ChunksForSource(s.Id).Count, Store.ChunksForSource(s.Id).Select(c => c.ChunkHash).Distinct().Count());

        // An exact copy is linked to the original, not indexed twice.
        File.Copy(f, V("Notes/Hot copy.md"));
        await Sync.ReconcileAsync(default);
        var copy = Source(_env, V("Notes/Hot copy.md"));
        Assert.Equal(s.Id, copy.LinkedToSourceId);
        Assert.Empty(ChunkIds(_env, copy.Id));
        AssertIndexesConsistent(_env);
    }

    [Fact] // PS-17
    public async Task PS17_knowledge_is_preserved_when_its_sources_are_removed()
    {
        var pdf = SyncTestKit.Pdf(V("Projects/Atlas/Atlas Spec.pdf"), "Atlas spec", pages: 2);
        await Sync.ReconcileAsync(default);
        var doc = Source(_env, pdf);
        var art = Store.GetArtifactByKey(DocumentPublisher.KeyFor(doc.Id))!;
        var note = V(art.NotePath);
        Assert.True(File.Exists(note));
        var noteText = File.ReadAllText(note);

        // A second copy of the document is independent evidence for the same knowledge.
        File.Copy(pdf, V("Projects/Atlas/Atlas Spec (copy).pdf"));
        await Sync.ReconcileAsync(default);

        // Remove the original: the copy still supports the note.
        File.Delete(pdf);
        await Sync.ReconcileAsync(default);
        Assert.Equal("current", Store.GetArtifactByKey(art.CanonicalKey)!.Status);
        Assert.Equal(noteText, File.ReadAllText(note));
        Assert.Single(Store.ListArtifacts(), a => a.Kind == "DocumentKnowledge");

        // Remove the last copy: the note is kept and flagged, never deleted.
        File.Delete(V("Projects/Atlas/Atlas Spec (copy).pdf"));
        await Sync.ReconcileAsync(default);
        var lost = Store.GetArtifactByKey(art.CanonicalKey)!;
        Assert.Equal("source-missing", lost.Status);
        Assert.True(File.Exists(note));
        Assert.Contains(Store.OpenFlags(), fl => fl.Subject == art.CanonicalKey && fl.Kind == "lost-only-source");

        // After the retention period the sources become Deleted; the knowledge note and its history remain.
        var deleted = _env.Get<IngestionPipeline>().ApplyRetention(now: DateTime.UtcNow.AddDays(_env.Options.Sync.MissingRetentionDays + 1));
        Assert.Equal(2, deleted);
        Assert.Equal("source-deleted", Store.GetArtifactByKey(art.CanonicalKey)!.Status);
        Assert.True(File.Exists(note));
        Assert.Equal(SourceStatus.Deleted, Store.GetSource(doc.Id)!.Status);
        Assert.NotEmpty(Store.RecentAudit(200, "source.deleted"));
        Assert.Contains(Store.RecentAudit(500), a => a.Subject == doc.Identity && a.Event == "source.missing"); // audit trail kept
    }
}
