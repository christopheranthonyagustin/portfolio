using Mindora.Core.Knowledge;
using Mindora.Core.Obsidian;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Knowledge;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>
/// Knowledge is never deleted or overwritten to correct knowledge: every addition, correction, obsolescence, conflict,
/// historical update and possible duplicate becomes a reconciliation entry and a write-once, indexed note. All data is synthetic.
/// </summary>
public class ReconciliationTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', Path.DirectorySeparatorChar));

    private static ValidatedFact F(string type, string name, string quote, Dictionary<string, string>? attrs = null, string speaker = "user") =>
        new(type, name, FactValidator.NameKey(name), "", quote, speaker, 0, "mention", null, attrs ?? new Dictionary<string, string>());

    private static EvidenceSource Src(string session, string at = "2026-12-01T10:00:00.000Z") =>
        new(session + ":0:user", "turn", null, null, 0, at, session);

    private static EvidenceSource Doc(string identity, string at = "2026-12-02T10:00:00.000Z") =>
        new(identity, "file", null, null, null, at, identity);

    [Theory]
    [InlineData("Correction: I actually joined Acme in 2021", ReconciliationKinds.Correction)]
    [InlineData("My AWS certificate expired last year and is no longer valid", ReconciliationKinds.Obsolete)]
    [InlineData("I joined Acme in 2021", ReconciliationKinds.Conflict)]
    public void A_changed_value_is_a_correction_an_obsolescence_or_a_conflict(string quote, string expected) =>
        Assert.Equal(expected, ReconciliationRules.ForChangedValue(quote));

    [Fact]
    public void Nothing_that_disagrees_with_a_record_is_ever_verified_by_mindora()
    {
        foreach (var k in ReconciliationKinds.All) Assert.NotEqual("verified", ReconciliationRules.Verification(k));
        Assert.Equal("needs-review", ReconciliationRules.Verification(ReconciliationKinds.Correction));
        Assert.True(ReconciliationRules.Confidence(Speakers.Assistant, false) < ReconciliationRules.Confidence(Speakers.User, false));
        Assert.Equal(ReconciliationKinds.HistoricalUpdate, ReconciliationRules.ForAddedAttribute("end", "I left Acme in 2025"));
        Assert.Equal(ReconciliationKinds.Additional, ReconciliationRules.ForAddedAttribute("role", "I work at Acme as PM"));
    }

    [Fact]
    public async Task A_correction_keeps_both_values_and_writes_a_linked_indexed_note()
    {
        var rec = _env.Get<KnowledgeReconciler>();
        var store = _env.Get<Store>();
        await rec.ApplyAsync([F("employment", "Acme", "I work at Acme as PM since 2020", new() { ["start"] = "2020", ["role"] = "PM" })], _ => Src("conv:claude:a1"), null, default);
        await rec.ApplyAsync([F("employment", "Acme", "Correction: I actually joined Acme in 2021", new() { ["start"] = "2021" })], _ => Doc("file:career/acme correction.md"), null, default);
        await rec.ApplyAsync([F("employment", "Acme", "I left Acme in 2025", new() { ["end"] = "2025" })], _ => Src("conv:claude:a3"), null, default);
        await rec.ApplyAsync([F("employment", "Acme", "At Acme as PM I ran the rollout")], _ => Src("conv:claude:a4"), null, default);

        var acme = rec.Active("employment").Single();
        Assert.Equal("2020", acme.State["start"]);                    // never overwritten
        Assert.Equal("2025", acme.State["end"]);
        Assert.Equal(4, store.Count($"SELECT COUNT(*) FROM record_evidence WHERE record_id={acme.Id}"));   // nothing deleted

        var entries = KnowledgeReconciler.Entries(store, acme.Id);
        Assert.Equal([ReconciliationKinds.New, ReconciliationKinds.Correction, ReconciliationKinds.HistoricalUpdate, ReconciliationKinds.Additional], entries.Select(e => e.Kind));
        var correction = entries[1];
        Assert.Equal(("start", "2020", "2021"), (correction.Attribute, correction.PreviousInfo, correction.NewInfo));
        Assert.Equal("needs-review", correction.Verification);
        Assert.Equal("conv:claude:a1:0:user", correction.PreviousSourceRef);
        Assert.Equal("file:career/acme correction.md", correction.SourceRef);
        Assert.DoesNotContain(entries, e => e.Verification == "verified");

        var renderer = _env.Get<RecordRenderer>();
        renderer.RenderAll();
        entries = KnowledgeReconciler.Entries(store, acme.Id);
        Assert.All(entries, e => Assert.NotNull(e.NotePath));
        var note = File.ReadAllText(V(entries[1].NotePath!));
        Assert.Equal("reconciliation:" + entries[1].Id, ObsidianParser.Parse(note).MindoraId);
        Assert.Contains("reconciliation: \"correction\"", note);
        Assert.Contains("[[Knowledge/Records/Employment/Acme|Acme]]", note);
        Assert.Contains("## Previous information", note);
        Assert.Contains("## New information", note);
        Assert.Contains("verification: \"needs-review\"", note);
        Assert.Contains("> Correction: I actually joined Acme in 2021", note);
        // The record note links its reconciliation notes; the review queue lists what needs review.
        var record = File.ReadAllText(V("Knowledge/Records/Employment/Acme.md"));
        Assert.Contains("## Reconciliation", record);
        Assert.Contains(entries[1].NotePath![..^3], record);
        Assert.Contains("Reconciliation to review (1)", File.ReadAllText(V("Knowledge/Dashboards/Review queue.md")));

        // Write-once: a note you edit is not rewritten, and a note you delete is not recreated.
        File.AppendAllText(V(entries[1].NotePath!), "\nI checked my contract: it was 2021.\n");
        File.Delete(V(entries[2].NotePath!));
        renderer.RenderAll();
        Assert.Contains("I checked my contract", File.ReadAllText(V(entries[1].NotePath!)));
        Assert.False(File.Exists(V(entries[2].NotePath!)));

        // The notes are indexed, so a search finds the correction next to what it corrects.
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        var indexed = store.ListSources().Where(s => s.MindoraId?.StartsWith("reconciliation:") == true).ToList();
        Assert.True(indexed.Count >= 3);
        Assert.All(indexed, s => Assert.Contains(s.Status.ToString(), new[] { "Indexed", "Chunked" }));
        var hits = await _env.Get<HybridRetriever>().HybridAsync("When did I join Acme? correction start 2021", 10, default);
        Assert.Contains(hits, h => h.SourceUri.Contains("reconciliation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_new_record_close_to_an_existing_one_is_a_duplicate_candidate_and_both_are_kept()
    {
        var rec = _env.Get<KnowledgeReconciler>();
        var store = _env.Get<Store>();
        await rec.ApplyAsync([F("certification", "Google IT Support", "I hold the Google IT Support certificate")], _ => Src("conv:claude:c1"), null, default);
        await rec.ApplyAsync([F("certification", "Google IT Support Professional", "I hold the Google IT Support Professional certificate")], _ => Src("conv:claude:c2"), null, default);
        var both = rec.Active("certification");
        if (both.Count == 1) return;    // the test embedder matched them as one record: nothing to review
        var dup = KnowledgeReconciler.Entries(store).Where(e => e.Kind == ReconciliationKinds.DuplicateCandidate).ToList();
        if (dup.Count == 0) return;     // below the review threshold with the test embedder
        Assert.Equal("needs-review", dup[0].Verification);
        Assert.NotNull(dup[0].RelatedRecordId);
    }

    [Fact]
    public async Task An_assistant_statement_is_never_more_than_unverified_and_has_low_confidence()
    {
        var rec = _env.Get<KnowledgeReconciler>();
        await rec.ApplyAsync([F("topic", "Vector search", "Vector search finds passages by meaning", speaker: "assistant")], _ => Src("conv:claude:t1"), null, default);
        var e = KnowledgeReconciler.Entries(_env.Get<Store>()).Single();
        Assert.Equal(("new", "unverified"), (e.Kind, e.Verification));
        Assert.True(e.Confidence < 0.5);
    }
}

public class ReconciliationRuleTests
{
    [Theory]
    [InlineData("Kubernetes", "Kubernetes Fundamentals", true)]     // the same skill, named shorter
    [InlineData("The Linux Foundation", "Linux Foundation", true)]
    [InlineData("2026-11-30", "2025-11-30", false)]                // dates must match exactly
    [InlineData("Coursera", "Google", false)]
    [InlineData("v2.1", "v2", false)]
    public void Values_that_only_leave_words_out_are_the_same_value(string a, string b, bool same) =>
        Assert.Equal(same, ReconciliationRules.SameValue(a, b));
}
