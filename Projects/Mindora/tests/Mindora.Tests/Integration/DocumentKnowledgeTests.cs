using System.Text.Json;
using Mindora.Core.Knowledge;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Knowledge;

namespace Mindora.Tests.Integration;

/// <summary>Documents (certificates, CVs, notes) go through the same extraction, validator and reconciler as chats. Synthetic data.</summary>
public class DocumentKnowledgeTests : IDisposable
{
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    private TestEnv Env(Func<string, string, string> reply)
    {
        var env = new TestEnv(chat: new FakeChat(reply));
        _envs.Add(env);
        return env;
    }

    private static string J(params object[] facts) => JsonSerializer.Serialize(new { facts });

    [Fact]
    public void A_document_is_split_into_parts_at_paragraphs()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"Paragraph {i}. " + new string('x', 90)));
        var parts = KnowledgeService.DocumentTurns(text, 500);
        Assert.True(parts.Count >= 6);
        Assert.All(parts, p => Assert.True(p.Text.Length <= 500 && p.Role == Speakers.Document));
        Assert.Equal(Enumerable.Range(0, parts.Count), parts.Select(p => p.Index));
        Assert.All(KnowledgeService.DocumentTurns(new string('y', 1200), 500), p => Assert.True(p.Text.Length <= 500));
    }

    [Fact]
    public async Task A_certificate_becomes_a_certification_and_proves_the_skill_without_first_person()
    {
        var env = Env((system, prompt) => system == KnowledgeExtractor.DocumentSystem && prompt.Contains("has successfully completed")
            ? J(new { type = "certification", name = "IT Security", quote = "Jordan Sample has successfully completed IT Security: Defense against the digital dark arts an online non-credit course offered through Coursera", speaker = "document",
                attributes = new { issuer = "Coursera", skill = "IT Security" } })
            : J());
        var dir = Path.Combine(env.Root, "pdf");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(env.Vault, "Certifications", "Coursera", "Coursera - IT Security.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(DocFixtures.Pdf(dir, "Coursera\nJun 12, 2022\nJordan Sample has successfully completed IT Security: Defense against the digital dark arts\nan online non-credit course offered through Coursera"), target);
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);

        var svc = env.Get<KnowledgeService>();
        Assert.Single(svc.PendingSources());
        var (done, remaining) = await svc.ExtractPendingSourcesAsync(10, default);
        Assert.Equal((1, 0), (done, remaining));
        var rec = env.Get<KnowledgeReconciler>();
        var cert = Assert.Single(rec.Active(RecordTypes.Certification));
        Assert.Equal("Coursera", cert.State["issuer"]);
        var skill = Assert.Single(rec.Active(RecordTypes.Skill));
        Assert.Equal("Achievement verified", skill.Stage);
        var store = env.Get<Store>();
        using (var c = store.Db.Open())
        {
            Assert.Equal("file:certifications/coursera/coursera - it security.pdf", Db.Scalar<string>(c, "SELECT source_ref FROM record_evidence WHERE record_id=$r", ("$r", cert.Id)));
            Assert.Equal("document", Db.Scalar<string>(c, "SELECT speaker FROM record_evidence WHERE record_id=$r", ("$r", cert.Id)));
        }
        Assert.Contains(KnowledgeReconciler.Entries(store, cert.Id), e => e.Kind == ReconciliationKinds.New && e.Verification == "unverified");
        // Unchanged document: not processed again.
        Assert.Empty(svc.PendingSources());
        Assert.Equal("unchanged", (await svc.ExtractSourceAsync(store.ListSources().Single(s => s.Title.Contains("IT Security")).Id, default)).Outcome);
    }

    [Fact]
    public async Task A_model_timeout_on_one_document_does_not_stop_the_others_and_it_is_retried_only_twice()
    {
        // Real rehearsal (2026-12-07): Ollama ran past its 120 s timeout on the CV and the whole run stopped.
        var env = Env((system, prompt) => prompt.Contains("slow document") ? throw new TaskCanceledException("timeout")
            : J(new { type = "project", name = "Harbor Tracker", quote = "I built Harbor Tracker for the port team", speaker = "document" }));
        env.WriteNote("Notes/A slow document.md", "# Slow\n\nThis slow document never finishes in the model.");
        env.WriteNote("Notes/Harbor.md", "# Harbor\n\nI built Harbor Tracker for the port team.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        var svc = env.Get<KnowledgeService>();
        var (done, _) = await svc.ExtractPendingSourcesAsync(10, default);
        Assert.Equal(2, done);
        Assert.Equal(RecordTypes.Project, Assert.Single(env.Get<KnowledgeReconciler>().Active()).Type);
        Assert.Single(svc.PendingSources());                 // the slow one is tried again once
        await svc.ExtractPendingSourcesAsync(10, default);
        Assert.Empty(svc.PendingSources());                  // then left alone until its content changes
        var store = env.Get<Store>();
        Assert.Equal(2, store.Count("SELECT COUNT(*) FROM extraction_runs WHERE outcome='failed'"));
    }

    [Fact]
    public async Task A_short_quote_from_a_document_is_recovered_from_its_sentence_and_adds_to_the_record()
    {
        // Real rehearsal (2026-12-07): the model returned a 3-character quote for the status update and the fact was lost.
        var env = Env((system, prompt) => prompt.Contains("I built")
            ? J(new { type = "project", name = "Harbor Tracker", quote = "I built Harbor Tracker for the port team", speaker = "document" })
            : J(new { type = "project", name = "Harbor Tracker", quote = "PM", speaker = "document", attributes = new { role = "project manager" } }));
        env.WriteNote("Projects/Harbor/README.md", "# Harbor\n\nI built Harbor Tracker for the port team.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        await env.Get<KnowledgeService>().ExtractPendingSourcesAsync(10, default);
        env.WriteNote("Projects/Harbor/Status.md", "# Status\n\nThe port team is happy. I was the project manager of Harbor Tracker until it went live.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        await env.Get<KnowledgeService>().ExtractPendingSourcesAsync(10, default);
        var rec = Assert.Single(env.Get<KnowledgeReconciler>().Active());
        Assert.Equal("project manager", rec.State["role"]);
        Assert.Contains(KnowledgeReconciler.Entries(env.Get<Store>(), rec.Id), e => e.Kind == ReconciliationKinds.Additional && e.Attribute == "role");
    }

    [Fact]
    public async Task A_design_document_cannot_state_facts_about_the_owner_and_generated_notes_are_never_extracted()
    {
        var env = Env((system, prompt) => system == KnowledgeExtractor.DocumentSystem
            ? J(new { type = "employment", name = "Acme", quote = "The candidate joined Acme in 2020 as a manager", speaker = "document", attributes = new { start = "2020" } },
                new { type = "organization", name = "Acme", quote = "The candidate joined Acme in 2020 as a manager", speaker = "document" })
            : J());
        env.WriteNote("Projects/Demo/docs/Hiring SRS.md", "# Hiring SRS\n\nThe candidate joined Acme in 2020 as a manager. The system shall store the employment history.");
        env.WriteNote("Knowledge/Records/Skills/SQLite.md", "---\nmindora_id: \"record:99\"\nmindora_kind: \"knowledge-record\"\n---\n# SQLite\n\nI use SQLite.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);

        var svc = env.Get<KnowledgeService>();
        var store = env.Get<Store>();
        var pending = svc.PendingSources();
        Assert.Single(pending);   // the record note is Mindora's own output, never a source of knowledge
        var r = await svc.ExtractSourceAsync(pending[0], default);
        Assert.Equal(("ok", 1, 1), (r.Outcome, r.Accepted, r.Rejected));
        Assert.Equal("not stated by you about yourself", r.Rejections.Single().Reason);
        Assert.Equal(RecordTypes.Organization, Assert.Single(env.Get<KnowledgeReconciler>().Active()).Type);
    }
}
