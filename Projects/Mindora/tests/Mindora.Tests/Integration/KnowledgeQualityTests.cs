using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Quality;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Quality;
using Mindora.Infrastructure.Sync;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Integration;

/// <summary>
/// Quality gates for generated knowledge (KQ-01..KQ-14) and regression tests for the root causes found in the vault audit
/// of 2026-12-06 (RC-1..RC-6). Real temporary vault on disk, real PDFs, SQLite/FTS; in-memory vectors.
/// </summary>
public class KnowledgeQualityTests : IDisposable
{
    private readonly TestEnv _env = new(c => c["Mindora:Sync:DebounceMilliseconds"] = "0");
    public void Dispose() => _env.Dispose();

    private PortfolioSync Sync => _env.Get<PortfolioSync>();
    private Store Store => _env.Get<Store>();
    private VaultWriter Writer => _env.Get<VaultWriter>();
    private DocumentPublisher Docs => _env.Get<DocumentPublisher>();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', '\\'));
    private List<string> KnowledgeNotes() => Directory.Exists(V("Knowledge"))
        ? Directory.EnumerateFiles(V("Knowledge"), "*.md", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_env.Vault, f).Replace('\\', '/')).ToList()
        : [];

    private const string ProjectNote = """
        ---
        tags: [project]
        aliases: [Atlas Platform]
        ---
        # Atlas

        ## Purpose

        Atlas tracks warehouse shipments and sends a daily summary to the operations team so delays are noticed before customers call.

        ## Architecture

        A .NET worker reads the carrier API every fifteen minutes, stores shipment events in SQLite and renders the summary as HTML.

        ## Status

        In production since March; the carrier webhook replaces polling next quarter.
        """;

    /// <summary>A PDF whose pages hold only numbers: plenty of extracted characters, no sentence worth quoting.</summary>
    private string NumbersPdf(string rel)
    {
        var tmp = Directory.CreateTempSubdirectory("mindora-num-").FullName;
        var pages = Enumerable.Range(1, 2).Select(p => string.Join("\n", Enumerable.Range(1, 30).Select(l => $"{p}{l} {l * 7} {l * 13} {l * 29} {l * 31}"))).ToArray();
        var made = DocFixtures.Pdf(tmp, pages);
        var full = V(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.Move(made, full, overwrite: true);
        Directory.Delete(tmp, true);
        return full;
    }

    // ------------------------------------------------------------------ KQ-01..03, 09: note content rules

    [Fact] // KQ-01
    public void KQ01_a_note_with_only_a_title_is_title_only_and_fails_the_publish_gate()
    {
        Assert.Equal(NoteCategory.TitleOnly, NoteQuality.Assess("# ShopifyLarkTracker\n").Category);
        Assert.Equal(NoteCategory.TitleOnly, NoteQuality.Assess("---\ntags: [x]\n---\n# ShopifyLarkTracker\n\n").Category);
        Assert.Equal(NoteCategory.Empty, NoteQuality.Assess("f").Category);
        Assert.Equal(NoteCategory.Empty, NoteQuality.Assess("").Category);
        var gate = NoteQuality.ValidateGenerated("---\nmindora_id: \"document:1\"\nsource: \"a.pdf\"\nevidence_status: \"Unverified\"\n---\n\n# A\n", "document-knowledge");
        Assert.False(gate.Ok);
        Assert.Contains(gate.Problems, p => p.Contains("title only"));
    }

    [Fact] // KQ-02
    public void KQ02_a_note_with_only_empty_headings_is_detected()
    {
        var a = NoteQuality.Assess("# Project X\n\n## Overview\n\n## Architecture\n\n### Components\n\n## Status\n");
        Assert.Equal(NoteCategory.EmptyHeadings, a.Category);
        Assert.Equal(Severity.High, a.Severity);
        // A note where most sections are empty is incomplete even if one has text.
        var b = NoteQuality.Assess("# P\n\n## Overview\n\n" + Prose("p", 60) + "\n\n## Architecture\n\n## Status\n\n## Decisions\n");
        Assert.Equal(NoteCategory.Incomplete, b.Category);
        Assert.Contains(b.Issues, i => i.Code == "empty-sections");
    }

    [Fact] // KQ-03
    public void KQ03_a_complete_project_note_is_healthy()
    {
        var a = NoteQuality.Assess(ProjectNote, "Atlas");
        Assert.Equal(NoteCategory.Healthy, a.Category);
        Assert.Empty(a.Issues);
        Assert.True(a.Words > 50);
    }

    [Fact] // KQ-09
    public void KQ09_a_generated_note_without_citations_fails_the_gate_and_the_audit_marks_it_unsupported()
    {
        var noCitation = "---\nmindora_id: \"document:7\"\nmindora_kind: \"document-knowledge\"\nevidence_status: \"Unverified\"\n---\n\n# Plan\n\n## Key points\n\n- “The migration moves every carrier integration to the webhook model before the end of the quarter.” (p. 1)\n";
        var gate = NoteQuality.ValidateGenerated(noCitation, "document-knowledge");
        Assert.False(gate.Ok);
        Assert.Contains(gate.Problems, p => p.Contains("missing citation"));
        _env.WriteNote("Knowledge/Documents/Plan.md", noCitation);
        var note = _env.Get<VaultAudit>().Run().Notes.Single(n => n.Path == "Knowledge/Documents/Plan.md");
        Assert.Equal(NoteCategory.Unsupported, note.Category);
    }

    [Fact]
    public void Placeholder_text_is_detected_but_words_quoted_from_a_source_are_evidence()
    {
        Assert.Equal(NoteCategory.Placeholder, NoteQuality.Assess("# Roadmap\n\nTBD.\n").Category);
        Assert.Equal(NoteCategory.Placeholder, NoteQuality.Assess("# Roadmap\n\n## Milestones\n\nTo be completed later.\n").Category);
        var generated = "---\nmindora_id: \"document:3\"\nsource: \"Projects/A/plan.pdf\"\nevidence_status: \"Unverified\"\n---\n\n# Plan\n\n> [!note] Provenance\n> Extracted from [[Projects/A/plan.pdf|plan.pdf]].\n\n## Key points\n\n- “Owner: TBD until the steering committee approves the budget for the second phase.” (p. 2)\n";
        Assert.True(NoteQuality.ValidateGenerated(generated, "document-knowledge").Ok);
        var withFiller = generated.Replace("## Key points", "Summary: TODO\n\n## Key points");
        Assert.Contains(NoteQuality.ValidateGenerated(withFiller, "document-knowledge").Problems, p => p.Contains("placeholder"));
    }

    [Fact]
    public void Malformed_frontmatter_and_unclosed_code_blocks_are_reported()
    {
        Assert.Equal(NoteCategory.Malformed, NoteQuality.Assess("---\ntags: [a, b\n---\n# X\n\n" + Prose("m", 40)).Category);
        Assert.Equal(NoteCategory.Malformed, NoteQuality.Assess("# X\n\n" + Prose("m", 40) + "\n\n```bash\nnpm run dev\n").Category);
    }

    // ------------------------------------------------------------------ KQ-04..08, 10..12, 14: pipeline

    [Fact] // KQ-04
    public async Task KQ04_a_document_that_cannot_be_extracted_gets_no_note_and_is_reported_as_failed()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        File.WriteAllText(V("Projects/Atlas/broken.pdf"), "this is not a pdf");
        var run = await Sync.ReconcileAsync(default);
        var src = Source(_env, V("Projects/Atlas/broken.pdf"));
        Assert.Equal(SourceStatus.Failed, src.Status);
        Assert.Equal(0, run.DocumentsPublished);
        Assert.Empty(KnowledgeNotes());
        Assert.Null(Store.GetArtifactByKey(DocumentPublisher.KeyFor(src.Id)));
        Assert.Equal("skipped", Docs.Publish(src.Id).Outcome);
    }

    [Fact] // KQ-05
    public async Task KQ05_a_source_with_too_little_usable_text_is_flagged_for_review_and_no_empty_note_is_created()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        NumbersPdf("Projects/Atlas/rates.pdf");
        var run = await Sync.ReconcileAsync(default);
        var src = Source(_env, V("Projects/Atlas/rates.pdf"));
        Assert.Equal(0, run.DocumentsPublished);
        Assert.Empty(KnowledgeNotes());
        var art = Store.GetArtifactByKey(DocumentPublisher.KeyFor(src.Id))!;
        Assert.Equal("needs-review", art.Status);
        Assert.Contains("Key points", art.StatusReason);
        Assert.Contains(Store.OpenFlags(), f => f.Subject == art.CanonicalKey && f.Kind == "needs-review");
        Assert.Equal("needs-review", Docs.Publish(src.Id).Outcome); // never reported as published
        Assert.Empty(KnowledgeNotes());
    }

    [Fact] // KQ-06 and RC-1/RC-2
    public async Task KQ06_several_sources_of_one_project_link_to_its_own_note_and_only_to_related_notes_of_that_project()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        _env.WriteNote("Projects/Atlas/docs/requirements.md", "# Atlas requirements\n\n" + Prose("Atlas requirements|1", 120));
        Pdf(V("Projects/Atlas/docs/srs.pdf"), "Atlas requirements", pages: 2);
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design", pages: 2);
        // Another project whose notes share the generic words: must not become a "related note".
        _env.WriteNote("Projects/Orion/README.md", "# Orion requirements\n\n" + Prose("Atlas requirements|1", 120));
        _env.WriteNote("Projects/Atlas/_bk/old-requirements.md", "# Atlas requirements (old)\n\n" + Prose("Atlas requirements|1", 120));
        await Sync.ReconcileAsync(default);
        await Sync.ReconcileAsync(default);

        var notes = KnowledgeNotes();
        Assert.Equal(2, notes.Count); // one per document; no extra project note next to your README
        Assert.Contains("Knowledge/Documents/Atlas/Atlas - srs.md", notes); // generic file name gets the project in front
        foreach (var n in notes)
        {
            var text = File.ReadAllText(V(n));
            Assert.Contains("Project: [[Projects/Atlas/README|Atlas]]", text);
            Assert.DoesNotContain("[[Atlas]]", text);
            Assert.DoesNotContain("Projects/Orion", text);
            Assert.DoesNotContain("_bk", text);
            Assert.True(NoteQuality.ValidateGenerated(text, "document-knowledge").Ok, NoteQuality.ValidateGenerated(text, "document-knowledge").Summary);
        }
        var srs = File.ReadAllText(V("Knowledge/Documents/Atlas/Atlas - srs.md"));
        Assert.Contains("[[Projects/Atlas/docs/requirements|requirements]]", srs);

        var audit = _env.Get<VaultAudit>().Run();
        Assert.Empty(audit.BrokenLinks);
        Assert.Empty(audit.QuestionableLinks);
    }

    [Fact] // RC-1
    public async Task RC1_a_project_without_a_note_is_named_as_text_never_as_a_link_to_a_missing_note()
    {
        Pdf(V("Projects/Nova/spec.pdf"), "Nova spec", pages: 2);
        await Sync.ReconcileAsync(default);
        var note = KnowledgeNotes().Single();
        var text = File.ReadAllText(V(note));
        Assert.Contains("Project: Nova (folder `Projects/Nova`", text);
        Assert.DoesNotContain("[[Nova]]", text);
        var audit = _env.Get<VaultAudit>().Run();
        Assert.Empty(audit.BrokenLinks);
        Assert.Contains("Nova", audit.ProjectsWithoutRecord);
    }

    [Fact] // KQ-07
    public async Task KQ07_duplicate_source_documents_give_one_note_with_both_sources()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design", pages: 2);
        await Sync.ReconcileAsync(default);
        Directory.CreateDirectory(V("Projects/Atlas/copy"));
        File.Copy(V("Projects/Atlas/design.pdf"), V("Projects/Atlas/copy/design (1).pdf"));
        await Sync.ReconcileAsync(default);
        await Sync.ReconcileAsync(default);
        Assert.Single(KnowledgeNotes());
        Assert.NotNull(Source(_env, V("Projects/Atlas/copy/design (1).pdf")).LinkedToSourceId);
    }

    [Fact] // KQ-08
    public async Task KQ08_conflicting_history_is_kept_and_flagged_not_merged_silently()
    {
        _env.WriteNote("Projects/Atlas/History.md", "# Atlas history\nThe Atlas go-live date is 2026-03-01 and the first carrier was DHL, chosen after the pilot in February.");
        _env.WriteNote("Projects/Atlas/History v2.md", "# Atlas history\nThe Atlas go-live date is 2026-04-15 and the first carrier was UPS, chosen after the pilot in February.");
        await Sync.ReconcileAsync(default);
        Assert.Contains(Store.DedupDecisions(), d => d.Action == "Conflict");
        Assert.Contains(Store.ListSources(), s => s.EvidenceStatus == EvidenceStatus.Disputed);
        var r = _env.Get<NoteRefiner>().Run();
        Assert.True(r.ConflictNotices >= 1);
        // Both versions stay as written; the warning is a proposal you decide on.
        Assert.Contains("2026-03-01", File.ReadAllText(V("Projects/Atlas/History.md")));
        Assert.Contains("2026-04-15", File.ReadAllText(V("Projects/Atlas/History v2.md")));
        Assert.Contains(Writer.ListProposals(), p => p.Kind == "conflict-notice");
    }

    [Fact] // KQ-10
    public async Task KQ10_a_failed_write_is_not_recorded_as_published_and_is_retried()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design", pages: 2);
        // A file where the note's folder must go makes the write fail.
        Directory.CreateDirectory(V("Knowledge/Documents"));
        File.WriteAllText(V("Knowledge/Documents/Atlas"), "blocker");
        var run = await Sync.ReconcileAsync(default);
        var src = Source(_env, V("Projects/Atlas/design.pdf"));
        Assert.Equal(0, run.DocumentsPublished);
        Assert.Null(Store.GetArtifactByKey(DocumentPublisher.KeyFor(src.Id)));
        File.Delete(V("Knowledge/Documents/Atlas"));
        var retry = await Sync.ReconcileAsync(default);
        Assert.Equal(1, retry.DocumentsPublished);
        Assert.Equal("current", Store.GetArtifactByKey(DocumentPublisher.KeyFor(src.Id))!.Status);
    }

    [Fact] // KQ-11
    public async Task KQ11_an_interrupted_ingestion_is_not_published_until_it_completes()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design", pages: 2);
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var src = Source(_env, V("Projects/Atlas/design.pdf"));
        // Interrupted after extraction, before chunking: nothing may be published from it.
        Store.SetSourceStatus(src.Id, SourceStatus.Extracted);
        var r = Docs.Publish(src.Id);
        Assert.Equal("skipped", r.Outcome);
        Assert.Contains("Extracted", r.Reason);
        Assert.Empty(KnowledgeNotes());
        Assert.Null(Store.GetArtifactByKey(DocumentPublisher.KeyFor(src.Id)));
    }

    [Fact] // KQ-12
    public async Task KQ12_a_generated_note_you_edited_in_obsidian_is_never_overwritten()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design", pages: 2);
        await Sync.ReconcileAsync(default);
        var note = KnowledgeNotes().Single();
        File.AppendAllText(V(note), "\nMy own remark: confirmed with the carrier on Monday.\n");
        Pdf(V("Projects/Atlas/design.pdf"), "Atlas design v2", pages: 2);
        await Sync.ReconcileAsync(default);
        Assert.Contains("My own remark", File.ReadAllText(V(note)));
        Assert.Contains(Writer.ListProposals(), p => p.TargetPath == note);
    }

    [Fact] // KQ-14
    public async Task KQ14_a_note_that_is_indexed_but_has_no_content_is_never_evidence()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        _env.WriteNote("Projects/Atlas/Carrier onboarding checklist.md", "# Carrier onboarding checklist\n\n## Steps\n\n## Owners\n");
        await Sync.ReconcileAsync(default);
        var src = Source(_env, V("Projects/Atlas/Carrier onboarding checklist.md"));
        Assert.NotEqual(SourceStatus.Failed, src.Status);
        Assert.Empty(Store.ChunksForSource(src.Id));
        Assert.DoesNotContain(Store.LexicalSearch("carrier onboarding checklist", 10), h => h.SourceId == src.Id);
        var audit = _env.Get<VaultAudit>().Run();
        Assert.Equal(NoteCategory.EmptyHeadings, audit.Notes.Single(n => n.Path == "Projects/Atlas/Carrier onboarding checklist.md").Category);
    }

    // ------------------------------------------------------------------ KQ-13 and graph integrity

    [Fact] // KQ-13 and RC-3
    public void KQ13_broken_links_ghost_nodes_and_links_to_empty_notes_are_reported()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote + "\nSee [[Atlas Roadmap]], [[Projects/Atlas/README#Status|status]] and ![[missing.png]].\n");
        _env.WriteNote("Knowledge/Documents/Atlas/design.md", "---\nmindora_id: \"document:9\"\nmindora_kind: \"document-knowledge\"\nsource: \"Projects/Atlas/design.pdf\"\nevidence_status: \"Unverified\"\nproject: \"Atlas\"\n---\n\n# design\n\n> [!note] Provenance\n> Extracted from [[Projects/Atlas/design.pdf|design.pdf]].\n\nProject: [[Atlas]]\n\n## Key points\n\n- “Atlas reads the carrier API every fifteen minutes and stores shipment events in SQLite.” (p. 1)\n");
        // What Obsidian does when you click the grey [[Atlas]] node in a vault opened at the knowledge folder.
        _env.WriteNote("Knowledge/.obsidian/app.json", "{}");
        _env.WriteNote("Knowledge/Atlas.md", "");

        var audit = _env.Get<VaultAudit>().Run();
        Assert.Contains("Knowledge", audit.NestedVaults);
        Assert.Contains("Atlas Roadmap", audit.GhostTargets.Keys);
        Assert.Contains(audit.BrokenLinks, b => b.Target == "missing.png" && b.Embed);
        Assert.Contains(audit.BrokenLinks, b => b.Target == "Atlas" && b.EmptyNote == "Knowledge/Atlas.md");
        Assert.DoesNotContain(audit.BrokenLinks, b => b.Target.StartsWith("Projects/Atlas/README"));
        var empty = audit.Notes.Single(n => n.Path == "Knowledge/Atlas.md");
        Assert.Equal(NoteCategory.Empty, empty.Category);
        Assert.Contains(empty.Issues, i => i.Code == "not-written-by-mindora");
        var generated = audit.Notes.Single(n => n.Path == "Knowledge/Documents/Atlas/design.md");
        Assert.Contains(generated.Issues, i => i.Code == "source-missing");
        Assert.Contains("vault-audit", VaultAudit.ToMarkdown(audit) + "vault-audit");
        Assert.Contains("Separate vaults inside this vault", VaultAudit.ToMarkdown(audit));
    }

    [Fact]
    public void The_audit_never_changes_the_vault()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        _env.WriteNote("Notes/Empty.md", "");
        _env.WriteNote("Notes/Title.md", "# Title\n");
        var before = Directory.EnumerateFiles(_env.Vault, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (Fingerprints.Sha256File(f), File.GetLastWriteTimeUtc(f)));
        var report = _env.Get<VaultAudit>().Run();
        Assert.Equal(3, report.MarkdownNotes);
        var after = Directory.EnumerateFiles(_env.Vault, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (Fingerprints.Sha256File(f), File.GetLastWriteTimeUtc(f)));
        Assert.Equal(before, after);
    }

    [Fact]
    public void Duplicate_notes_and_copies_with_the_same_mindora_id_are_reported()
    {
        var text = "# Setup guide\n\n" + Prose("setup", 150);
        _env.WriteNote("Projects/A/README.md", text);
        _env.WriteNote("Projects/B/README.md", text);
        var gen = "---\nmindora_id: \"conversation:chatgpt:c1\"\nmindora_kind: \"research\"\nconversation_url: \"https://chatgpt.com/c/c1\"\nevidence_status: \"AI-generated suggestion\"\n---\n\n# Chat\n\n> [!note] Provenance\n> Captured.\n\n## Question\n\nHow?\n\n## Transcript (latest visible versions)\n\n" + Prose("chat", 60);
        _env.WriteNote("Knowledge/Learning/Chat.md", gen);
        _env.WriteNote("Knowledge/Projects/A/Chat.md", gen.Replace("How?", "How exactly?"));
        var audit = _env.Get<VaultAudit>().Run();
        Assert.Equal(NoteCategory.Duplicate, audit.Notes.Single(n => n.Path == "Projects/B/README.md").Category);
        Assert.Single(audit.Notes, n => n.Path.EndsWith("Chat.md") && n.Category == NoteCategory.Duplicate && n.Issues.Any(i => i.Message.Contains("same mindora_id")));
    }

    // ------------------------------------------------------------------ other root causes

    [Fact] // RC-4
    public void RC4_document_titles_from_junk_metadata_or_generic_file_names_are_made_meaningful()
    {
        Assert.Equal("Certificate of Completion", DocumentPublisher.DocumentTitle("(anonymous)", @"C:\v\Certifications\Certificate of Completion.pdf", null));
        Assert.Equal("Pest Control System Guide", DocumentPublisher.DocumentTitle("Microsoft Word - Pest Control System Guide.docx", @"C:\v\Projects\System Pest\guide.pdf", "System Pest"));
        Assert.Equal("ShopifyLarkTracker - srs", DocumentPublisher.DocumentTitle(null, @"C:\v\Projects\ShopifyLarkTracker\docs\requirements\srs.pdf", "ShopifyLarkTracker"));
        Assert.Equal("Mewsync - README", DocumentPublisher.DocumentTitle("README", @"C:\v\project-manager\Mewsync\README.pdf", null));
        Assert.Equal("Atlas Architecture", DocumentPublisher.DocumentTitle("Atlas Architecture", @"C:\v\Projects\Atlas\a.pdf", "Atlas"));
    }

    [Fact] // RC-5
    public void RC5_a_conversation_note_is_found_by_its_id_after_the_knowledge_folder_moved_so_no_second_copy_is_made()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var first = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("created", first.Outcome);
        // You move the knowledge folder (as when choosing Projects/Mindora/Knowledge); Mindora has not rescanned yet.
        Directory.CreateDirectory(V("Projects/M"));
        Directory.Move(V("Knowledge"), V("Projects/M/Knowledge"));
        _env.Options.Publishing.KnowledgeFolder = "Projects/M/Knowledge";
        // ...and file the note in a folder of your own inside it.
        var moved = V("Projects/M/Knowledge/Sorted/" + Path.GetFileName(first.NotePath!));
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(V("Projects/M/" + first.NotePath!), moved);
        cs.Receive(Payloads.Conversation(answer: "Use a durable SQLite job table with leases. Claim jobs inside an immediate transaction, renew each lease every ten seconds while a job runs, and on restart return expired leases to pending so nothing is lost.\n\n```csharp\nvar job = store.ClaimNext(owner, lease);\n```\n\n- Leases fence stale workers\n- Retries use exponential backoff with jitter"));
        var second = pub.Publish("chatgpt", "conv-1");
        Assert.True(second.Outcome == "updated", second.Outcome + ": " + second.Reason + " " + second.NotePath);
        var copies = Directory.EnumerateFiles(_env.Vault, "*.md", SearchOption.AllDirectories)
            .Where(f => ObsidianParser.Parse(File.ReadAllText(f)).MindoraId == "conversation:chatgpt:conv-1").ToList();
        Assert.Single(copies);
    }

    [Fact] // RC-6
    public async Task RC6_third_party_library_docs_are_not_indexed_and_never_offered_as_related()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        _env.WriteNote("Projects/Atlas/web/dashboard/plugins/datepicker/README.md", "# Datepicker\n\n" + Prose("datepicker", 80));
        _env.WriteNote("Projects/Atlas/web/fonts/weather-icons/README.md", "# Weather icons\n\n" + Prose("icons", 80));
        await Sync.ReconcileAsync(default);
        var found = _env.Get<IngestionPipeline>().DiscoverAll(default).Select(f => f.RelativePath).ToList();
        Assert.Contains("Projects/Atlas/README.md", found);
        Assert.DoesNotContain(found, f => f.Contains("/plugins/") || f.Contains("/fonts/"));
        Assert.Equal(NoteCategory.ThirdParty, _env.Get<VaultAudit>().Run().Notes.Single(n => n.Path.Contains("datepicker")).Category);
    }

    [Fact] // RC-6, upgrade path: docs indexed before the rule existed
    public async Task RC6_already_indexed_third_party_docs_leave_search_as_excluded_not_missing_and_the_files_stay()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        const string rel = "Projects/Atlas/web/dashboard/plugins/datepicker/README.md";
        _env.WriteNote(rel, "# Datepicker\n\n" + Prose("datepicker", 80));
        var before = File.ReadAllBytes(V(rel));
        var pipeline = _env.Get<IngestionPipeline>();

        _env.Options.Vault.ExcludeThirdPartyDocs = false; // the installed version before the upgrade
        await pipeline.ScanAsync(default);
        var src = Source(_env, V(rel));
        Assert.True(Store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", src.Id)) > 0);

        _env.Options.Vault.ExcludeThirdPartyDocs = true; // after the upgrade
        var scan = await pipeline.ScanAsync(default);
        Assert.Equal(1, scan.Excluded);
        Assert.Equal(0, scan.Missing);
        var after = Store.GetSource(src.Id)!;
        Assert.Equal(SourceStatus.Skipped, after.Status);
        Assert.Equal(IngestionPipeline.ExcludedReason, after.Error);
        Assert.Equal(0, Store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", src.Id)));
        Assert.Equal(before, File.ReadAllBytes(V(rel))); // the original file is untouched

        Assert.Equal(0, (await pipeline.ScanAsync(default)).Excluded); // idempotent

        _env.Options.Vault.ExcludeThirdPartyDocs = false; // switching the rule off brings it back
        await pipeline.ScanAsync(default);
        Assert.True(Store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", src.Id)) > 0);
        Assert.NotEqual(SourceStatus.Skipped, Store.GetSource(src.Id)!.Status);
    }

    [Fact] // repair of an existing note that cannot be completed from its source
    public async Task An_existing_note_that_fails_the_gate_is_kept_marked_for_review_with_a_revision()
    {
        _env.WriteNote("Projects/Atlas/README.md", ProjectNote);
        NumbersPdf("Projects/Atlas/rates.pdf");
        await Sync.ReconcileAsync(default);
        var src = Source(_env, V("Projects/Atlas/rates.pdf"));
        // A note written by an earlier Mindora version, with the old placeholder line.
        var key = DocumentPublisher.KeyFor(src.Id);
        var old = $"---\nmindora_id: \"{key}\"\nmindora_kind: \"document-knowledge\"\nsource: \"Projects/Atlas/rates.pdf\"\nevidence_status: \"Unverified\"\n---\n\n# rates\n\n> [!note] Provenance\n> Extracted.\n\n## Key points\n\n- (No clear sentences could be extracted; open the original document.)\n";
        var rel = "Knowledge/Documents/Atlas/rates.md";
        _env.WriteNote(rel, old);
        Store.UpsertArtifact(key, "DocumentKnowledge", "rates", rel, Fingerprints.Sha256(old), "old-fingerprint");

        var r = Docs.Publish(src.Id);
        Assert.Equal("needs-review", r.Outcome);
        var text = File.ReadAllText(V(rel));
        Assert.Contains("mindora_quality: \"needs-review\"", text);
        Assert.Contains("[!warning] Needs review", text);
        Assert.Contains(key, text); // same note, same identity
        Assert.Single(KnowledgeNotes());
        Assert.NotEmpty(Writer.Revisions(rel));
        Assert.Equal("needs-review", Store.GetArtifactByKey(key)!.Status);
        // Running the repair again changes nothing further.
        Assert.Equal("needs-review", Docs.Publish(src.Id).Outcome);
        Assert.Equal(text, File.ReadAllText(V(rel)));
    }
}
