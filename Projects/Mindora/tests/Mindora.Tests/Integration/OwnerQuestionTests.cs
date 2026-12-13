using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>
/// Findings of the full re-read of the real vault (2026-12-07): "what is on my CV" cited chat answers and the SRS instead
/// of the CV; two different certificates from the same template were reported as conflicting; a forced re-index indexed
/// every copy of a file on its own. All details below are synthetic.
/// </summary>
public class OwnerQuestionTests : IDisposable
{
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    private TestEnv NewEnv() { var e = new TestEnv(); _envs.Add(e); return e; }

    private static string Pdf(string dir, params string[] pages) { Directory.CreateDirectory(dir); return DocFixtures.Pdf(dir, pages); }

    private static RetrievedChunk C(long id, string uri, string title, double score, SourceKind kind = SourceKind.Document, EvidenceStatus status = EvidenceStatus.Unverified, string text = "") =>
        new() { ChunkId = id, SourceId = id, SourceUri = uri, Title = title, Score = score, Kind = kind, Status = status, Text = text };

    // ---------------------------------------------------------------- 1. ranking for questions about the owner

    [Theory]
    [InlineData("What is on my CV? Summarize my work experience.", OwnerTopic.Career)]
    [InlineData("Which Coursera certifications do I have?", OwnerTopic.Credentials)]
    [InlineData("What skills do I have?", OwnerTopic.Skills)]
    [InlineData("Where did I study for my degree?", OwnerTopic.Education)]
    [InlineData("What is a Coursera certificate worth?", OwnerTopic.None)]   // not about the owner
    [InlineData("How does BM25 ranking work?", OwnerTopic.None)]
    public void Questions_about_the_owner_are_recognised(string query, OwnerTopic expected)
    {
        var topics = OwnerQuestions.Topics(query);
        if (expected == OwnerTopic.None) Assert.Equal(OwnerTopic.None, topics);
        else Assert.True(topics.HasFlag(expected), $"{query}: {topics}");
    }

    [Fact]
    public void The_owners_documents_move_above_chat_answers_and_design_documents_and_nothing_is_removed()
    {
        var ranked = new List<RetrievedChunk>
        {
            C(1, "conv:chatgpt:abc:25:assistant", "List personal details - response 25", 0.90, SourceKind.ConversationTurn, EvidenceStatus.AiGeneratedSuggestion),
            C(2, "file:projects/mindora/docs/mindora srs 2.0.docx", "MINDORA SRS 2.0", 0.85),
            C(3, "conv:gemini:def:2:user", "Assessment - prompt 2", 0.80, SourceKind.ConversationTurn),
            C(4, "file:christopher_agustin_cv_master_pm_v2.2.pdf", "Christopher_Agustin_CV_MASTER_PM_V2.2", 0.70),
            C(5, "file:certifications/coursera/google it support/coursera - it security.pdf", "Coursera - IT Security", 0.65),
        };
        var cv = OwnerQuestions.Reorder(ranked.Select(r => r with { }).ToList(), OwnerQuestions.Topics("What is on my CV? Summarize my work experience."));
        Assert.Equal(4, cv[0].ChunkId);
        Assert.Equal(5, cv.Count);
        Assert.True(cv.FindIndex(c => c.ChunkId == 1) > cv.FindIndex(c => c.ChunkId == 3), "an AI answer ranks below the owner's own words");

        var certs = OwnerQuestions.Reorder(ranked.Select(r => r with { }).ToList(), OwnerQuestions.Topics("Which Coursera certifications do I have?"));
        Assert.Equal([4, 5], certs.Take(2).Select(c => c.ChunkId).Order());
        Assert.Equal([1, 2], certs.TakeLast(2).Select(c => c.ChunkId).Order());

        // Not about the owner: the order is untouched.
        Assert.Equal([1, 2, 3, 4, 5], OwnerQuestions.Reorder(ranked, OwnerTopic.None).Select(c => c.ChunkId));
    }

    [Fact]
    public void A_record_note_ranks_below_the_certificate_it_was_built_from()
    {
        var ranked = new List<RetrievedChunk>
        {
            C(1, "file:knowledge/records/certifications/kubernetes fundamentals.md", "Kubernetes Fundamentals", 0.90, SourceKind.GeneratedNote, EvidenceStatus.AiGeneratedSuggestion),
            C(2, "file:certifications/linux foundation/kubernetes fundamentals.pdf", "Kubernetes Fundamentals certificate", 0.80),
        };
        var r = OwnerQuestions.Reorder(ranked, OwnerQuestions.Topics("When did I complete the Kubernetes Fundamentals certification?"));
        Assert.Equal([2, 1], r.Select(c => c.ChunkId));
    }

    [Fact]
    public async Task What_is_on_my_cv_ranks_the_cv_above_a_requirements_document_about_cvs()
    {
        var env = NewEnv();
        File.Copy(Pdf(Path.Combine(env.Root, "cv"),
                "JORDAN Q. SAMPLE\nRiverton, Exampleland\nSUMMARY: Delivery manager.",
                "PROFESSIONAL EXPERIENCE\nSenior Project Manager, Example Logistics (2019 - present)\n- Led the warehouse system rollout for 40 sites.\nProject Manager, Sample Retail (2014 - 2019)"),
            Path.Combine(env.Vault, "Jordan_Sample_CV_2026.pdf"));
        env.WriteNote("Projects/Mindora/docs/MINDORA SRS 2.0.md",
            "# MINDORA SRS 2.0\n\n## Initial profile learning\n\nMindora shall read the owner's CV and summarize the work experience on the CV: each job, employer and period of work experience. " +
            "A question such as what is on my CV shall be answered from the CV and the work experience it lists.");
        env.WriteNote("Learning/Career notes.md", "# Career notes\n\nThe assistant summarized your CV: work experience in project management, and what is on your CV overall.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);

        var trace = await env.Get<HybridRetriever>().TraceAsync("What is on my CV? Summarize my work experience.", RetrievalMode.HybridRerank, default);
        Assert.True(trace.Ranked[0].SourceUri.Contains("jordan_sample_cv", StringComparison.OrdinalIgnoreCase),
            string.Join(" | ", trace.Ranked.Select(r => $"{r.SourceUri} {r.Score} {r.Retriever}")));
        Assert.Contains(trace.Ranked, r => r.SourceUri.Contains("srs", StringComparison.OrdinalIgnoreCase)); // moved down, not removed
    }

    // ---------------------------------------------------------------- 2. conflicts

    private const string Template = "Coursera\n{0}\nJun 12, 2022\nJordan Sample\nhas successfully completed\n{1}\nan online non-credit course authorized by Example University and offered through Coursera\nVerify at coursera.org/verify/{2}";

    [Fact]
    public void Two_certificates_from_one_template_are_different_subjects_not_a_conflict()
    {
        RetrievedChunk Cert(long id, string course, string date, string code) =>
            C(id, $"file:certifications/coursera/{course.ToLowerInvariant()}.pdf", "Coursera - " + course, 0.8, text: string.Format(Template, date, course, code));
        var security = Cert(1, "IT Security", "Jun 12, 2022", "AB12CD34");
        var python = Cert(2, "Crash Course on Python", "Mar 3, 2021", "ZX98YW76");
        Assert.False(QueryEngine.SameSubject(security, python));
        Assert.Empty(QueryEngine.FindConflicts([security, python]));

        // The same certificate stated twice with a different date is still a conflict.
        var again = security with { ChunkId = 3, SourceId = 3, SourceUri = "file:notes/security cert.md", Title = "Coursera - IT Security (copy)", Text = string.Format(Template, "Jun 12, 2023", "IT Security", "AB12CD34").Replace("Jun 12, 2022", "Jun 12, 2023") };
        Assert.True(QueryEngine.SameSubject(security, again));
        Assert.NotEmpty(QueryEngine.FindConflicts([security, again]));
    }

    [Fact]
    public void A_date_on_its_own_line_is_compared_regression_2026_12_13()
    {
        // Root cause: ConflictClaims ignores lines under 18 characters or 4 words, so a certificate's standalone date
        // line was never compared and one certificate stated with two dates was not reported.
        var original = C(10, "file:certifications/coursera/it security.pdf", "Coursera - IT Security", 0.8, text: string.Format(Template, "Jun 12, 2022", "IT Security", "AB12CD34"));
        var sameDate = original with { ChunkId = 11, SourceId = 11, SourceUri = "file:notes/it security copy.md", Title = "Coursera - IT Security (copy)" };
        var otherDate = sameDate with { ChunkId = 12, SourceId = 12, Text = original.Text.Replace("Jun 12, 2022", "Jun 12, 2023") };
        var isoDate = sameDate with { ChunkId = 13, SourceId = 13, Text = original.Text.Replace("Jun 12, 2022", "2023-06-12") };
        Assert.Empty(QueryEngine.FindConflicts([original, sameDate]));
        var conflict = Assert.Single(QueryEngine.FindConflicts([original, otherDate]));
        Assert.Contains("jun 12, 2023", conflict);
        Assert.NotEmpty(QueryEngine.FindConflicts([original, isoDate]));
    }

    [Fact]
    public async Task Asking_for_my_certifications_lists_them_without_a_false_conflict()
    {
        var env = NewEnv();
        void Cert(string rel, string course, string date, string code)
        {
            var full = Path.Combine(env.Vault, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.Copy(Pdf(Path.Combine(env.Root, "c" + code), string.Format(Template, date, course, code)), full);
        }
        Cert("Certifications/Coursera/Coursera - IT Security.pdf", "IT Security", "Jun 12, 2022", "AB12CD34");
        Cert("Certifications/Coursera/Coursera - Crash Course on Python.pdf", "Crash Course on Python", "Mar 3, 2021", "ZX98YW76");
        Cert("Certifications/Coursera/Coursera - System Administration.pdf", "System Administration", "Sep 9, 2021", "QQ11RR22");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);

        // Ingestion does not mark them as disputed versions of each other either.
        var store = env.Get<Store>();
        Assert.Equal(0, store.Count("SELECT COUNT(*) FROM sources WHERE evidence_status='Disputed'"));

        // A certificate marked Disputed by the old rule (a recorded conflict with another certificate) is cleared when it
        // is processed again; a recorded conflict with a real other version would keep it.
        var security = store.ListSources().Single(s => s.Title.Contains("IT Security"));
        var python = store.ListSources().Single(s => s.Title.Contains("Python"));
        store.SetEvidenceStatus(security.Id, EvidenceStatus.Disputed);
        store.AddDedupDecision(security.Id, security.Identity, new DedupDecision(DedupAction.Conflict, "old rule", python.Id, 0.6, "near-duplicate-conflict"));
        await env.Get<IngestionPipeline>().IngestFileAsync(security.Path!, default, identityOverride: security.Identity, force: true);
        Assert.Equal(EvidenceStatus.Unverified, store.GetSource(security.Id)!.EvidenceStatus);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);

        var a = await env.Get<QueryEngine>().AskAsync("Which Coursera certifications do I have?", default);
        Assert.False(a.InsufficientEvidence, a.Text);
        Assert.Empty(a.Conflicts);
        Assert.DoesNotContain(a.Citations, c => c.Status == EvidenceStatus.Disputed);
        Assert.DoesNotContain("conflicting", a.Text);
        Assert.True(a.Citations.Count(c => c.SourceUri.Contains("certifications/coursera", StringComparison.OrdinalIgnoreCase)) >= 2, a.Text);
        // Every cited file carries its Obsidian link.
        Assert.All(a.Citations.Where(c => c.SourceUri.StartsWith("file:certifications/")), c => Assert.StartsWith("[[Certifications/Coursera/Coursera - ", c.ObsidianLink));
    }

    // ---------------------------------------------------------------- 3. duplicates survive a forced re-index

    [Fact]
    public async Task A_forced_reindex_keeps_identical_copies_linked_to_one_canonical_source()
    {
        var env = NewEnv();
        const string body = "# Warehouse rollout\n\nThe warehouse management rollout covered forty sites and replaced paper picking lists with handheld scanners.";
        env.WriteNote("Projects/Alpha/README.md", body);
        env.WriteNote("Projects/Backup/Alpha copy/README.md", body);
        env.WriteNote("Projects/Backup/Alpha copy 2/README.md", body);
        var pipeline = env.Get<IngestionPipeline>();
        var store = env.Get<Store>();
        await pipeline.ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        string Count() => $"{store.Count("SELECT COUNT(*) FROM sources WHERE linked_to_source_id IS NOT NULL")} linked, {store.Count("SELECT COUNT(DISTINCT source_id) FROM chunks")} chunked";
        Assert.Equal("2 linked, 1 chunked", Count());

        // What 'mindora reindex' does: every source with a file is processed again, forced, in id order.
        foreach (var s in store.ListSources().Where(s => s.Path is not null && File.Exists(s.Path)).OrderBy(s => s.Id))
            await pipeline.IngestFileAsync(s.Path!, default, identityOverride: s.Identity, force: true);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        Assert.Equal("2 linked, 1 chunked", Count());

        // The canonical copy is the earliest one, and its search results appear once.
        var hits = await env.Get<HybridRetriever>().HybridAsync("warehouse rollout handheld scanners", 10, default);
        Assert.Single(hits.Select(h => h.SourceId).Distinct());
    }
}
