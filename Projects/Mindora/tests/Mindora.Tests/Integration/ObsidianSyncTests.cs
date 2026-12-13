using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Sync;
using Mindora.Infrastructure.Vault;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Integration;

/// <summary>
/// Acceptance tests for native Obsidian vault integration and two-way synchronization (SRS 17, OB-01..OB-12).
/// Real temporary vault on disk, real Markdown parsing, real SQLite/FTS, in-memory vector store.
/// </summary>
public class ObsidianSyncTests : IDisposable
{
    private readonly TestEnv _env = new(c => c["Mindora:Sync:DebounceMilliseconds"] = "0");
    public void Dispose() => _env.Dispose();

    private PortfolioSync Sync => _env.Get<PortfolioSync>();
    private Store Store => _env.Get<Store>();
    private VaultWriter Writer => _env.Get<VaultWriter>();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', '\\'));

    private const string RichFront = "status: active\ntags: [project, design]\naliases: [Orion Plan, OP]\ncreated: 2026-11-02";

    private string RichNote() =>
        "---\n" + RichFront + "\n---\n# Orion\n\nSee [[Notes/Target|the target]], [[Glossary#Terms|terms]] and [[Glossary]].\n\n![[diagram.png]]\n\n![[Projects/Orion/Orion Brief.pdf]]\n\n" +
        "#inline-tag\n\n" + Prose("Orion|1", 170) + "\n";

    private void SeedVault()
    {
        _env.WriteNote("Notes/Target.md", Note("Target"));
        _env.WriteNote("Glossary.md", Note("Glossary", frontmatter: "tags: [reference]"));
        _env.WriteNote("Projects/Orion/Orion.md", RichNote());
        File.WriteAllBytes(V("Projects/Orion/diagram.png"), [137, 80, 78, 71]);
        SyncTestKit.Pdf(V("Projects/Orion/Orion Brief.pdf"), "Orion brief");
        _env.WriteNote(".obsidian/plugins/x/README.md", "# plugin readme should never be ingested");
        _env.WriteNote(".trash/Old.md", Note("Trashed"));
        _env.WriteNote("Knowledge/_Mindora Proposals/Proposal 0001 - X.md", "---\nmindora_id: \"proposal-1\"\n---\n# review copy");
    }

    [Fact] // OB-01
    public void OB01_discovery_finds_notes_and_documents_and_learns_conventions_without_touching_the_vault()
    {
        SeedVault();
        var before = Directory.EnumerateFiles(_env.Vault, "*", SearchOption.AllDirectories).ToDictionary(f => f, Fingerprints.Sha256File);
        var found = _env.Get<IngestionPipeline>().DiscoverAll(default).Select(f => f.RelativePath).ToList();
        Assert.Contains("Notes/Target.md", found);
        Assert.Contains("Projects/Orion/Orion.md", found);
        Assert.Contains("Projects/Orion/Orion Brief.pdf", found);
        Assert.DoesNotContain(found, f => f.StartsWith(".obsidian") || f.StartsWith(".trash") || f.Contains("_Mindora Proposals"));
        var conv = _env.Get<VaultScanner>().DiscoverConventions(_env.Vault);
        Assert.Contains("status", conv.FrontmatterKeys.Keys);
        Assert.Contains("project", conv.Tags.Keys);
        Assert.True(conv.NotesWithWikiLinks >= 1);
        Assert.Equal(before, Directory.EnumerateFiles(_env.Vault, "*", SearchOption.AllDirectories).ToDictionary(f => f, Fingerprints.Sha256File));
    }

    [Fact] // OB-02
    public async Task OB02_indexing_records_text_links_tags_aliases_and_backlinks()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        var orion = Source(_env, V("Projects/Orion/Orion.md"));
        Assert.Equal(SourceStatus.Indexed, orion.Status);
        Assert.True(Searchable(_env, "orion"));
        var tags = Store.Rows("SELECT tag FROM tags WHERE source_id=$s", r => r.GetString(0), ("$s", orion.Id));
        Assert.Contains("project", tags);
        Assert.Contains("inline-tag", tags);
        Assert.Contains("Orion Plan", Store.Rows("SELECT alias FROM aliases WHERE source_id=$s", r => r.GetString(0), ("$s", orion.Id)));
        var links = Store.Rows("SELECT kind, target, target_source_id FROM links WHERE from_source_id=$s", r => (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2)), ("$s", orion.Id));
        Assert.Contains(links, l => l.Item1 == "wikilink" && l.Item2 == "Notes/Target" && l.Item3 == Source(_env, V("Notes/Target.md")).Id);
        Assert.Contains(links, l => l.Item1 == "embed" && l.Item2 == "Projects/Orion/Orion Brief.pdf" && l.Item3 == Source(_env, V("Projects/Orion/Orion Brief.pdf")).Id);
        // Backlink: Target is reachable from Orion.
        Assert.Contains(Store.Neighbors([Source(_env, V("Notes/Target.md")).Id]), n => n.SourceId == orion.Id && n.Via == "backlink");
        AssertIndexesConsistent(_env);
    }

    [Fact] // OB-03 + OB-04
    public async Task OB03_OB04_frontmatter_tags_aliases_wikilinks_and_embeds_are_preserved_byte_for_byte()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        var orionPath = V("Projects/Orion/Orion.md");
        var original = File.ReadAllText(orionPath);

        // Something Mindora must change in the note: a linked note was renamed outside Obsidian.
        File.Move(V("Notes/Target.md"), V("Notes/Target Renamed.md"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.LinkNotesProposed);
        Assert.Equal(original, File.ReadAllText(orionPath)); // nothing written without approval
        var p = Writer.ListProposals().Single(x => x.TargetPath == "Projects/Orion/Orion.md");
        var approved = Writer.Approve(p.Id, "tester");
        Assert.Equal("updated", approved.Outcome);

        var updated = File.ReadAllText(orionPath);
        Assert.Equal(original.Replace("[[Notes/Target|the target]]", "[[Notes/Target Renamed|the target]]"), updated);
        var before = ObsidianParser.Parse(original, "Orion");
        var after = ObsidianParser.Parse(updated, "Orion");
        Assert.Equal(before.FrontmatterBlock, after.FrontmatterBlock);
        Assert.Equal(before.Tags, after.Tags);
        Assert.Equal(before.Aliases, after.Aliases);
        Assert.Equal(before.Links.Where(l => l.IsEmbed).Select(l => l.Target), after.Links.Where(l => l.IsEmbed).Select(l => l.Target));
        Assert.Contains("[[Glossary#Terms|terms]]", updated);
        Assert.Single(Writer.Revisions("Projects/Orion/Orion.md")); // the original is kept as a revision
    }

    [Fact] // OB-05
    public async Task OB05_manual_edits_in_obsidian_are_detected_and_reindexed()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        var target = V("Notes/Target.md");
        File.AppendAllText(target, "\n## Added in Obsidian\n\n" + Prose("manual", 60) + " manualeditmarker.\n");
        // Through the watcher path (Obsidian saves the file).
        var inc = await Sync.SyncPathsAsync([target], default);
        Assert.Equal(1, inc.Scan.Updated);
        Assert.True(Searchable(_env, "manualeditmarker"));
        Assert.Equal(2, Source(_env, target).Version);

        // A generated note edited by you: Mindora's next update becomes a proposal, your text stays.
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var first = pub.Publish("chatgpt", "conv-1");
        var note = V(first.NotePath!);
        File.AppendAllText(note, "\nMy own remark in Obsidian.\n");
        await Sync.SyncPathsAsync([note], default);
        await _env.Get<Mindora.Infrastructure.Indexing.VectorIndexer>().IndexPendingAsync(default); // the worker's conversation job indexes captures
        var conv = Payloads.Conversation();
        cs.Receive(conv with { Turns = [.. conv.Turns, new CapturedTurn { Index = 1, Role = "user", Text = "And what about retention of missing files?" },
            new CapturedTurn { Index = 1, Role = "assistant", Text = "Missing files stay recoverable for thirty days, then they are marked deleted while history is kept." }] });
        var second = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("proposed", second.Outcome);
        Assert.Contains("My own remark in Obsidian.", File.ReadAllText(note));
        await Sync.SyncPathsAsync([V(second.Transcript!.NotePath!)], default); // the watcher sees the evidence transcript
        await _env.Get<Mindora.Infrastructure.Indexing.VectorIndexer>().IndexPendingAsync(default); // the worker's conversation job indexes captures
        AssertIndexesConsistent(_env);
    }

    [Fact] // OB-06
    public async Task OB06_create_rename_move_and_delete_in_obsidian_are_detected()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        var w = _env.Get<PortfolioWatcher>();

        var created = _env.WriteNote("Inbox/Idea.md", Note("Idea", marker: "ideamarker"));
        w.Raise(created);
        var r1 = await Sync.SyncPathsAsync(w.Drain(force: true)!.Paths, default);
        Assert.Equal(1, r1.Scan.Created);
        var id = Source(_env, created).Id;

        File.Move(created, V("Inbox/Idea Renamed.md"));
        w.Raise(created); w.Raise(V("Inbox/Idea Renamed.md"));
        var r2 = await Sync.SyncPathsAsync(w.Drain(force: true)!.Paths, default);
        Assert.Equal(1, r2.Scan.Relocated);

        Directory.CreateDirectory(V("Areas/Ideas"));
        File.Move(V("Inbox/Idea Renamed.md"), V("Areas/Ideas/Idea Renamed.md"));
        w.Raise(V("Inbox/Idea Renamed.md")); w.Raise(V("Areas/Ideas/Idea Renamed.md"));
        var r3 = await Sync.SyncPathsAsync(w.Drain(force: true)!.Paths, default);
        Assert.Equal(1, r3.Scan.Relocated);
        Assert.Equal(id, Source(_env, V("Areas/Ideas/Idea Renamed.md")).Id);

        File.Delete(V("Areas/Ideas/Idea Renamed.md"));
        w.Raise(V("Areas/Ideas/Idea Renamed.md"));
        var r4 = await Sync.SyncPathsAsync(w.Drain(force: true)!.Paths, default);
        Assert.Equal(1, r4.Scan.Missing);
        Assert.Equal(SourceStatus.Missing, Store.GetSource(id)!.Status);
        Assert.False(Searchable(_env, "ideamarker"));
        Assert.Equal(["renamed", "moved"], Store.PathHistory(id).OrderBy(h => h.At).Select(h => h.Reason).ToArray());
        AssertIndexesConsistent(_env);
    }

    [Fact] // OB-07
    public void OB07_updates_never_overwrite_a_concurrent_edit()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var first = pub.Publish("chatgpt", "conv-1");
        var note = V(first.NotePath!);
        var conv = Payloads.Conversation();
        cs.Receive(conv with { Turns = [.. conv.Turns, new CapturedTurn { Index = 1, Role = "user", Text = "How do I keep notes in sync?" },
            new CapturedTurn { Index = 1, Role = "assistant", Text = "Reconcile on start, watch for changes and never overwrite a note that changed underneath you." }] });

        // You save the note in Obsidian at the very moment Mindora writes its update.
        Writer.BeforeWriteHook = path => { if (path == note) File.AppendAllText(path, "\nTyped while Mindora was writing.\n"); };
        var r = pub.Publish("chatgpt", "conv-1");
        Writer.BeforeWriteHook = null;
        Assert.Equal("proposed", r.Outcome);
        var text = File.ReadAllText(note);
        Assert.Contains("Typed while Mindora was writing.", text);
        Assert.DoesNotContain("never overwrite a note that changed underneath you", text);
        Assert.Contains(Store.RecentAudit(50, "publish.concurrent_edit"), a => a.Event == "publish.concurrent_edit");

        // Approving a proposal whose target changed after it was made is refused, not forced.
        var p = Writer.ListProposals().Single(x => x.TargetPath == first.NotePath);
        File.AppendAllText(note, "\nAnother edit after the proposal.\n");
        Assert.Equal("refused", Writer.Approve(p.Id, "tester").Outcome);
        Assert.Contains("Another edit after the proposal.", File.ReadAllText(note));
    }

    [Fact] // OB-08
    public async Task OB08_link_integrity_after_a_move_and_no_broken_links_left()
    {
        SeedVault();
        var gen = _env.WriteNote("Knowledge/Summaries/Glossary Summary.md", "---\nmindora_id: \"proposal-gs\"\n---\n# Summary\n\nFrom [[Glossary]] and [[Glossary#Terms]].\n");
        await Sync.ReconcileAsync(default);
        Store.UpsertArtifact("proposal-gs", "Summary", "Glossary Summary", "Knowledge/Summaries/Glossary Summary.md", Fingerprints.Sha256(File.ReadAllText(gen)), "fp");
        Assert.Equal(0, BrokenLinks());

        // Renamed and moved outside Obsidian: bare-name links no longer resolve.
        Directory.CreateDirectory(V("Reference"));
        File.Move(V("Glossary.md"), V("Reference/Terms Glossary.md"));
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.Scan.Relocated);
        Assert.True(File.ReadAllText(gen).Contains("[[Terms Glossary]]"), File.ReadAllText(gen) + " | " + string.Join(" | ", Store.RecentAudit(400).Where(a => a.Event.StartsWith("links") || a.Event.StartsWith("sync.followup") || a.Event.StartsWith("refine") || a.Event.StartsWith("publish")).Select(a => a.Event + " " + a.Subject + " " + a.Detail)));
        Assert.Contains("[[Terms Glossary#Terms]]", File.ReadAllText(gen));
        // Your note gets a proposal; approve it and every link resolves again.
        foreach (var p in Writer.ListProposals().Where(p => p.Kind == "link-update")) Assert.Equal("updated", Writer.Approve(p.Id, "tester").Outcome);
        Assert.Contains("[[Terms Glossary#Terms|terms]]", File.ReadAllText(V("Projects/Orion/Orion.md")));
        await Sync.ReconcileAsync(default);
        Assert.Equal(0, BrokenLinks());
        // Identity and aliases survive: same source, aliases from frontmatter still recorded.
        var moved = Source(_env, V("Reference/Terms Glossary.md"));
        Assert.Contains(Store.PathHistory(moved.Id), h => h.Reason == "moved and renamed");
    }

    private long BrokenLinks() =>
        _env.Get<SyncReport>().Build().Sections.Where(s => s.Name is "Broken wikilinks" or "Missing embeds").Sum(s => s.Count);

    [Fact] // OB-09
    public async Task OB09_duplicate_notes_are_prevented()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        // The brief is already linked from a note of yours: no separate document note is created.
        var brief = Source(_env, V("Projects/Orion/Orion Brief.pdf"));
        Assert.Null(Store.GetArtifactByKey(DocumentPublisher.KeyFor(brief.Id)));
        Assert.Equal("covered", _env.Get<DocumentPublisher>().Publish(brief.Id).Outcome);

        // A document without a note gets exactly one note, however often it is published.
        SyncTestKit.Pdf(V("Projects/Orion/Orion Budget.pdf"), "Orion budget");
        await Sync.ReconcileAsync(default);
        var budget = Source(_env, V("Projects/Orion/Orion Budget.pdf"));
        var dp = _env.Get<DocumentPublisher>();
        Assert.Equal("unchanged", dp.Publish(budget.Id).Outcome);
        Assert.Equal("unchanged", dp.Publish(budget.Id).Outcome);
        Assert.Single(Directory.EnumerateFiles(V("Knowledge/Documents"), "*.md", SearchOption.AllDirectories));

        // A conversation published repeatedly stays one note.
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var n1 = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("unchanged", pub.Publish("chatgpt", "conv-1").Outcome);
        Assert.Single(Directory.EnumerateFiles(V("Knowledge"), Path.GetFileName(n1.NotePath!), SearchOption.AllDirectories));

        // A copied generated note is reported as a duplicate (Mindora keeps writing to the original only).
        File.Copy(V(n1.NotePath!), V("Notes/Copied note.md"));
        await Sync.ReconcileAsync(default);
        Assert.Equal(1, _env.Get<SyncReport>().Build().Sections.Single(s => s.Name == "Duplicate generated notes").Count);
        var key = ObsidianParser.Parse(File.ReadAllText(V(n1.NotePath!))).MindoraId!;
        Assert.Equal(n1.NotePath, Store.GetArtifactByKey(key)!.NotePath);
        Assert.Equal("unchanged", pub.Publish("chatgpt", "conv-1").Outcome);
    }

    [Fact] // OB-10
    public async Task OB10_markdown_sqlite_fts_and_vectors_stay_in_sync_through_a_session_of_changes()
    {
        SeedVault();
        await Sync.ReconcileAsync(default);
        AssertIndexesConsistent(_env);
        File.AppendAllText(V("Notes/Target.md"), "\n" + Prose("append", 80) + "\n");
        File.Move(V("Glossary.md"), V("Glossary Moved.md"));
        File.Delete(V("Projects/Orion/Orion Brief.pdf"));
        _env.WriteNote("Notes/Brand New.md", Note("Brand new"));
        SyncTestKit.Pdf(V("Projects/Orion/Orion Budget.pdf"), "Orion budget");
        await Sync.ReconcileAsync(default);
        await Sync.ReconcileAsync(default);
        AssertIndexesConsistent(_env);
        // Every live vault Markdown file is registered with the hash that is on disk.
        foreach (var f in _env.Get<IngestionPipeline>().DiscoverAll(default))
            Assert.Equal(Fingerprints.Sha256File(f.FullPath), Source(_env, f.FullPath).ContentHash);
    }

    [Fact] // OB-11
    public async Task OB11_offline_edits_and_note_deletions_are_recovered_without_recreating_deleted_notes()
    {
        SeedVault();
        SyncTestKit.Pdf(V("Projects/Orion/Orion Budget.pdf"), "Orion budget");
        await Sync.ReconcileAsync(default);
        await Sync.ReconcileAsync(default);
        var budget = Source(_env, V("Projects/Orion/Orion Budget.pdf"));
        var art = Store.GetArtifactByKey(DocumentPublisher.KeyFor(budget.Id))!;

        // Offline: you delete Mindora's note, edit another note, and rename a third.
        var deletedText = File.ReadAllText(V(art.NotePath));
        File.Delete(V(art.NotePath));
        File.AppendAllText(V("Notes/Target.md"), "\nOffline addition offlinemarker.\n");
        File.Move(V("Glossary.md"), V("Glossary 2026.md"));
        await Sync.ReconcileAsync(default);

        Assert.Equal("note-deleted", Store.GetArtifactByKey(art.CanonicalKey)!.Status);
        Assert.False(File.Exists(V(art.NotePath)));
        Assert.Equal("skipped", _env.Get<DocumentPublisher>().Publish(budget.Id).Outcome); // not recreated
        Assert.True(Searchable(_env, "offlinemarker"));
        Assert.Equal(SourceStatus.Indexed, Source(_env, V("Glossary 2026.md")).Status);

        // Restoring the note (e.g. from the recycle bin) resumes updates.
        Assert.Contains(Store.OpenFlags(), f => f.Subject == art.CanonicalKey && f.Kind == "note-deleted");
        File.WriteAllText(V(art.NotePath), deletedText);
        await Sync.ReconcileAsync(default);
        Assert.Equal("current", Store.GetArtifactByKey(art.CanonicalKey)!.Status);
        Assert.DoesNotContain(Store.OpenFlags(), f => f.Subject == art.CanonicalKey);
        Assert.Equal("unchanged", _env.Get<DocumentPublisher>().Publish(budget.Id).Outcome);
        AssertIndexesConsistent(_env);
    }

    [Fact] // OB-12
    public async Task OB12_document_knowledge_is_published_with_provenance_links_and_follows_the_source()
    {
        _env.WriteNote("Projects/Atlas/Atlas.md", Note("Atlas"));
        SyncTestKit.Pdf(V("Projects/Atlas/Atlas Architecture.pdf"), "Atlas architecture", pages: 3, marker: "pdfmarker");
        var run = await Sync.ReconcileAsync(default);
        Assert.Equal(1, run.DocumentsPublished);
        var pdf = Source(_env, V("Projects/Atlas/Atlas Architecture.pdf"));
        var art = Store.GetArtifactByKey(DocumentPublisher.KeyFor(pdf.Id))!;
        Assert.Equal("Knowledge/Documents/Atlas/Atlas Architecture.md", art.NotePath);
        var text = File.ReadAllText(V(art.NotePath));
        var note = ObsidianParser.Parse(text, "Atlas Architecture");
        Assert.Equal(art.CanonicalKey, note.MindoraId);
        Assert.Equal("Projects/Atlas/Atlas Architecture.pdf", note.Frontmatter["source"]?.ToString());
        Assert.Contains("[[Projects/Atlas/Atlas Architecture.pdf|Atlas Architecture.pdf]]", text);
        // The project line links the project's own note by path (a bare [[Atlas]] would be a dangling link if that note did not exist).
        Assert.Contains("Project: [[Projects/Atlas/Atlas|Atlas]]", text);
        Assert.Matches(@"“[^”]{50,}” \(p\. [123]\)", text);
        Assert.Contains("mindora/document", note.Tags);
        // Knowledge is answerable from the original document (cited to the PDF), and the note is not indexed twice.
        var hits = Store.LexicalSearch("pdfmarker", 5);
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal(pdf.Id, h.SourceId));
        await Sync.ReconcileAsync(default);
        Assert.Equal(SourceStatus.Skipped, Source(_env, V(art.NotePath)).Status);
        Assert.Empty(Writer.ListProposals());

        // The PDF moves: same note, provenance updated, nothing duplicated.
        Directory.CreateDirectory(V("Projects/Atlas/Specs"));
        File.Move(V("Projects/Atlas/Atlas Architecture.pdf"), V("Projects/Atlas/Specs/Atlas Architecture.pdf"));
        var moved = await Sync.ReconcileAsync(default);
        Assert.True(moved.Scan.Relocated == 1, string.Join("; ", moved.Scan.Changes.Select(c => $"{c.Kind} {c.Identity} <- {c.OldIdentity}")));
        Assert.Equal(pdf.Id, Source(_env, V("Projects/Atlas/Specs/Atlas Architecture.pdf")).Id);
        var after = File.ReadAllText(V(art.NotePath));
        Assert.Contains("[[Projects/Atlas/Specs/Atlas Architecture.pdf|Atlas Architecture.pdf]]", after);
        Assert.Single(Directory.EnumerateFiles(V("Knowledge/Documents"), "*.md", SearchOption.AllDirectories));

        // The PDF changes: the note is refreshed (old note kept as a revision).
        await Sync.ReconcileAsync(default); // registers the note's own provenance update
        SyncTestKit.Pdf(V("Projects/Atlas/Specs/Atlas Architecture.pdf"), "Atlas architecture v2", pages: 3);
        var changed = await Sync.ReconcileAsync(default);
        Assert.Equal(1, changed.Scan.Updated);
        Assert.Equal("current", Store.GetArtifactByKey(art.CanonicalKey)!.Status);
        Assert.Contains("version 2", File.ReadAllText(V(art.NotePath)));
        Assert.NotEmpty(Writer.Revisions(art.NotePath));
        await Sync.ReconcileAsync(default);
        AssertIndexesConsistent(_env);
    }
}
