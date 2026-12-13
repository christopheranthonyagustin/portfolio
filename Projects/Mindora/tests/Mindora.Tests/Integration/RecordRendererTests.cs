using Mindora.Core.Conversations;
using Mindora.Core.Knowledge;
using Mindora.Core.Obsidian;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Knowledge;

namespace Mindora.Tests.Integration;

/// <summary>Phase 3: record notes, Home and dashboards; "## My notes" is kept; edits become proposals; deletions are respected.</summary>
public class RecordRendererTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', Path.DirectorySeparatorChar));
    private RecordRenderer Renderer => _env.Get<RecordRenderer>();

    private static ValidatedFact F(string type, string name, string quote, string signal = "mention", string? project = null, Dictionary<string, string>? attrs = null) =>
        new(type, name, FactValidator.NameKey(name), "", quote, "user", 0, signal, project, attrs ?? new Dictionary<string, string>());

    private async Task SeedAsync()
    {
        _env.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "q1", Url = "https://claude.ai/chat/q1", Title = "SQLite quiz",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "I ran sqlite3 with WAL in Mindora." }, new CapturedTurn { Index = 1, Role = "assistant", Text = "Good." }]
        });
        _env.Get<TranscriptPublisher>().Publish("claude", "q1");
        var src = new EvidenceSource("conv:claude:q1:0:user", "turn", "claude", "q1", 0, "2026-12-06T10:00:00.000Z", "conv:claude:q1");
        var rec = _env.Get<KnowledgeReconciler>();
        await rec.ApplyAsync([F("skill", "SQLite", "I ran sqlite3 with WAL in Mindora.", "project-use", "Mindora"),
                              F("employment", "Acme", "I work at Acme as PM", attrs: new() { ["start"] = "2020" })], _ => src, null, default);
        await rec.ApplyAsync([F("employment", "Acme", "I joined Acme in 2021", attrs: new() { ["start"] = "2021" })],
            _ => src with { SourceRef = "conv:claude:q1:2:user", TurnIndex = 2 }, null, default);
    }

    [Fact]
    public async Task Renders_records_home_and_dashboards_with_evidence_links()
    {
        await SeedAsync();
        var r = Renderer.RenderAll();
        Assert.Equal(0, r.Proposed);

        var skill = File.ReadAllText(V("Knowledge/Records/Skills/SQLite.md"));
        var parsed = ObsidianParser.Parse(skill);
        Assert.StartsWith("record:", parsed.MindoraId);
        Assert.Contains("stage: \"Applied\"", skill);
        Assert.Contains("> I ran sqlite3 with WAL in Mindora.", skill);
        Assert.Contains("said by you", skill);
        Assert.Contains("[[Knowledge/Evidence/Conversations/Claude/", skill);
        Assert.Contains("used-in [[Knowledge/Records/Projects/Mindora|Mindora]]", skill);
        Assert.Contains("\n## My notes\n", skill);
        Assert.True(File.Exists(V("Knowledge/Records/Projects/Mindora.md")));

        var home = File.ReadAllText(V("Knowledge/Home.md"));
        Assert.Contains("[[Knowledge/Dashboards/Skills by stage|Skills by stage]]", home);
        Assert.Contains("Applied", File.ReadAllText(V("Knowledge/Dashboards/Skills by stage.md")));
        Assert.Contains("[[Knowledge/Records/Skills/SQLite|SQLite]]", File.ReadAllText(V("Knowledge/Dashboards/Projects.md")));
        var review = File.ReadAllText(V("Knowledge/Dashboards/Review queue.md"));
        Assert.Contains("Contradictions", review);
        Assert.Contains("'2020'", review);
        Assert.Contains("Waiting for your decision", File.ReadAllText(V("Knowledge/Records/Employment/Acme.md")));
        Assert.True(File.Exists(V("Knowledge/Dashboards/Timeline.md")));

        // Nothing changed: a second render writes nothing.
        var again = Renderer.RenderAll();
        Assert.Equal(0, again.Created + again.Updated + again.Proposed);

        // A scan indexes the record notes; Home and the dashboards (only links) are skipped, not indexed again.
        await _env.Get<Mindora.Infrastructure.Ingestion.IngestionPipeline>().ScanAsync(default);
        var store = _env.Get<Store>();
        Assert.Equal(0, store.Count("SELECT COUNT(*) FROM sources WHERE mindora_id LIKE 'dashboard:%' AND status <> 'Skipped'"));
        Assert.True(store.Count("SELECT COUNT(*) FROM sources WHERE mindora_id LIKE 'dashboard:%'") == 5);
        var recs = store.ListSources().Where(s => s.MindoraId?.StartsWith("record:") == true).Select(s => $"{s.Identity}={s.Status}/{s.Error}").ToList();
        Assert.True(recs.Count(r => r.Contains("=Indexed") || r.Contains("=Chunked")) >= 2, string.Join(" | ", recs));
    }

    [Fact]
    public async Task My_notes_are_kept_and_an_edit_above_them_becomes_a_proposal()
    {
        await SeedAsync();
        Renderer.RenderAll();
        var path = V("Knowledge/Records/Skills/SQLite.md");
        var withMine = File.ReadAllText(path).Replace("*(Your own notes. Mindora never changes this section.)*", "I also used SQLite at work.");
        File.WriteAllText(path, withMine);

        // New evidence: the note is updated, and "My notes" is carried over.
        var rec = _env.Get<KnowledgeReconciler>();
        await rec.ApplyAsync([F("skill", "SQLite", "sqlite3 mindora.db \".backup b.db\"", "practice")],
            _ => new EvidenceSource("conv:claude:q1:4:user", "turn", "claude", "q1", 4, "2026-12-07T09:00:00.000Z", "conv:claude:q1"), null, default);
        var r = Renderer.RenderAll();
        Assert.True(r.Updated >= 1);
        var after = File.ReadAllText(path);
        Assert.Contains("I also used SQLite at work.", after);
        Assert.Contains(".backup b.db", after);

        // An edit of the generated part: the next update is proposed, the note is left as you wrote it.
        var edited = after.Replace("# SQLite", "# SQLite (my title)");
        File.WriteAllText(path, edited);
        await rec.ApplyAsync([F("skill", "SQLite", "I use SQLite daily")],
            _ => new EvidenceSource("conv:claude:q1:6:user", "turn", "claude", "q1", 6, "2026-12-07T10:00:00.000Z", "conv:claude:q1"), null, default);
        var r2 = Renderer.RenderAll();
        Assert.Equal(1, r2.Proposed);
        Assert.Equal(edited, File.ReadAllText(path));
        Assert.Single(_env.Get<Mindora.Infrastructure.Publishing.VaultWriter>().ListProposals());
    }

    [Fact]
    public void Split_and_join_keep_my_notes()
    {
        var note = RecordRenderer.Join("---\nmindora_id: \"record:1\"\n---\n\n# X\n", "mine\n\nmore");
        var (gen, mine) = RecordRenderer.Split(note);
        Assert.Equal("mine\n\nmore", mine);
        Assert.Equal("---\nmindora_id: \"record:1\"\n---\n\n# X\n", gen);
        Assert.Null(RecordRenderer.Split("# no section").MyNotes);
    }

    [Fact]
    public void Empty_database_renders_home_and_dashboards_only()
    {
        var r = Renderer.RenderAll();
        Assert.Equal(5, r.Created);
        Assert.Contains("no records yet", File.ReadAllText(V("Knowledge/Home.md")));
        Assert.False(Directory.Exists(V("Knowledge/Records")));
        Assert.Equal(5, Renderer.RenderAll().Unchanged);
    }
}
