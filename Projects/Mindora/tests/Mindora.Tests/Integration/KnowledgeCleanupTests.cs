using Mindora.Core.Conversations;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;

namespace Mindora.Tests.Integration;

/// <summary>The knowledge-folder cleanup removes only unedited Mindora-generated notes, backs them up, and they do not come back.</summary>
public class KnowledgeCleanupTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', Path.DirectorySeparatorChar));
    private GeneratedNotes Notes => _env.Get<GeneratedNotes>();

    private string Generated(string key, string rel, string text)
    {
        var body = new NoteBuilder().Front("mindora_id", key).Front("mindora_kind", "test").H1(text).Para(text + " body").Build();
        var (r, _) = Notes.Publish(key, "DocumentKnowledge", text, rel, body, Fingerprints.ContentFingerprint(body), "test", []);
        Assert.Equal("created", r.Outcome);
        return rel;
    }

    private void Seed()
    {
        Generated("doc:a", "Knowledge/Documents/A.md", "Alpha");
        Generated("doc:b", "Knowledge/Projects/X/B.md", "Beta");
        Generated("doc:edited", "Knowledge/Documents/Edited.md", "Gamma");
        File.AppendAllText(V("Knowledge/Documents/Edited.md"), "\nMy own line.\n");
        // A transcript (Evidence) is kept even though it is generated and unedited.
        _env.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "c1", Url = "https://claude.ai/chat/c1", Title = "Quiz",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "What is WAL?" }, new CapturedTurn { Index = 1, Role = "assistant", Text = "Write-ahead logging." }]
        });
        _env.Get<TranscriptPublisher>().Publish("claude", "c1");
        Directory.CreateDirectory(V("Knowledge/Learning"));
        File.WriteAllText(V("Knowledge/Learning/Mine.md"), "# My note\n\nWritten by me.\n");
        File.WriteAllText(V("Knowledge/Learning/Marker.md"), "---\nmindora_id: \"gone:1\"\n---\n# Old\n\ntext\n");
        File.WriteAllText(V("Knowledge/Stub.md"), "");
        Directory.CreateDirectory(V("Knowledge/.obsidian"));
        File.WriteAllText(V("Knowledge/.obsidian/app.json"), "{}");
    }

    [Fact]
    public void Plan_deletes_only_unedited_generated_notes_outside_evidence()
    {
        Seed();
        var plan = _env.Get<KnowledgeCleanup>().Plan();
        Assert.Equal(["Knowledge/Documents/A.md", "Knowledge/Projects/X/B.md"], plan.Delete.Select(e => e.Path).Order().ToArray());
        string ActionOf(string rel) => plan.Entries.Single(e => e.Path == rel).Action;
        Assert.Equal(CleanupAction.Keep, ActionOf("Knowledge/Documents/Edited.md"));
        Assert.Equal(CleanupAction.Keep, ActionOf("Knowledge/Learning/Mine.md"));
        Assert.Equal(CleanupAction.Uncertain, ActionOf("Knowledge/Learning/Marker.md"));
        Assert.Equal(CleanupAction.Keep, ActionOf("Knowledge/Stub.md"));
        Assert.Equal(CleanupAction.Keep, ActionOf("Knowledge/.obsidian/app.json"));
        Assert.All(plan.Entries.Where(e => e.Path.StartsWith("Knowledge/Evidence/")), e => Assert.Equal(CleanupAction.Keep, e.Action));
        Assert.Contains(plan.Entries, e => e.Path.StartsWith("Knowledge/Evidence/Conversations/Claude/"));
        var report = KnowledgeCleanup.Report(plan, applied: false);
        Assert.Contains("| Documents | 1 | 1 | 0 |", report);
    }

    [Fact]
    public void Apply_refuses_while_the_notes_would_be_written_again()
    {
        Seed();
        var cleanup = _env.Get<KnowledgeCleanup>();
        Assert.Throws<InvalidOperationException>(() => cleanup.Apply(cleanup.Plan(), Path.Combine(_env.Data, "bk")));
        Assert.True(File.Exists(V("Knowledge/Documents/A.md")));
    }

    [Fact]
    public void Apply_backs_up_deletes_retires_and_the_notes_are_not_written_again()
    {
        Seed();
        _env.Options.Publishing.ClassifiedConversationNotes = false;
        _env.Options.Publishing.PublishDocuments = false;
        var cleanup = _env.Get<KnowledgeCleanup>();
        var plan = cleanup.Plan();
        var a = plan.Delete.Single(e => e.Path.EndsWith("A.md"));
        // Edited after the plan: kept.
        File.AppendAllText(V("Knowledge/Projects/X/B.md"), "\nedited later\n");
        var folder = Path.Combine(_env.Data, "bk");
        var (deleted, skipped, _) = cleanup.Apply(plan, folder);

        Assert.Equal(1, deleted);
        Assert.Equal(1, skipped);
        Assert.False(File.Exists(V("Knowledge/Documents/A.md")));
        Assert.True(File.Exists(V("Knowledge/Projects/X/B.md")));
        Assert.True(File.Exists(V("Knowledge/Documents/Edited.md")));
        var copy = Path.Combine(folder, "files", "Knowledge", "Documents", "A.md");
        Assert.Equal(a.Sha256, Fingerprints.Sha256File(copy));
        Assert.Equal("retired", _env.Get<Store>().GetArtifactByKey("doc:a")!.Status);

        // Not recreated by a later publish, and not treated as a note you deleted.
        var body = new NoteBuilder().Front("mindora_id", "doc:a").H1("Alpha 2").Para("x").Build();
        var (r, _) = Notes.Publish("doc:a", "DocumentKnowledge", "Alpha", "Knowledge/Documents/A.md", body, "fp2", "test", []);
        Assert.Equal("skipped", r.Outcome);
        Assert.False(File.Exists(V("Knowledge/Documents/A.md")));
        Assert.Equal("retired", _env.Get<Store>().GetArtifactByKey("doc:a")!.Status);
        Assert.True(File.Exists(V("Knowledge/Learning/Mine.md")));
        Assert.True(File.Exists(V("Knowledge/Stub.md")));
    }

    [Fact]
    public void Fresh_empties_the_folder_except_obsidian_and_transcripts_are_written_again()
    {
        Seed();
        _env.Options.Publishing.ClassifiedConversationNotes = false;
        _env.Options.Publishing.PublishDocuments = false;
        var cleanup = _env.Get<KnowledgeCleanup>();
        var plan = cleanup.Plan(fresh: true);
        Assert.Equal(["Knowledge/.obsidian/app.json"], plan.Keep.Select(e => e.Path).ToArray());
        var folder = Path.Combine(_env.Data, "fresh");
        var (removed, skipped, _) = cleanup.Apply(plan, folder, keepCopies: false);

        Assert.Equal(plan.Delete.Count(), removed);
        Assert.Equal(0, skipped);
        Assert.Equal([V("Knowledge/.obsidian/app.json")], Directory.GetFiles(V("Knowledge"), "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(folder, "files")));
        var store = _env.Get<Store>();
        Assert.Equal("retired", store.GetArtifactByKey("doc:a")!.Status);
        Assert.Equal("retired", store.GetArtifactByKey("doc:edited")!.Status);
        var tkey = TranscriptPublisher.KeyFor("claude", "c1");
        Assert.Equal("planned", store.GetArtifactByKey(tkey)!.Status);

        // The transcript is written again from the database; the retired notes are not.
        var t = _env.Get<TranscriptPublisher>().Publish("claude", "c1");
        Assert.Equal("created", t.Outcome);
        Assert.True(File.Exists(V(t.NotePath!)));
        Assert.Equal("current", store.GetArtifactByKey(tkey)!.Status);
        Assert.Equal(2, Directory.GetFiles(V("Knowledge"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Classified_notes_off_still_writes_the_transcript()
    {
        _env.Options.Publishing.ClassifiedConversationNotes = false;
        var answer = string.Join(" ", Enumerable.Repeat("SQLite write-ahead logging lets readers continue while a writer appends to the WAL file, and a checkpoint copies pages back.", 12));
        _env.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "c2", Url = "https://claude.ai/chat/c2", Title = "WAL deep dive",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "Explain how SQLite WAL mode and checkpoints work in detail, with an example." },
                     new CapturedTurn { Index = 1, Role = "assistant", Text = answer },
                     new CapturedTurn { Index = 2, Role = "user", Text = "And how do long readers block checkpoints in my project?" },
                     new CapturedTurn { Index = 3, Role = "assistant", Text = answer }]
        });
        var r = _env.Get<ConversationPublisher>().Publish("claude", "c2");
        Assert.NotNull(r.Transcript);
        Assert.Equal("created", r.Transcript!.Outcome);
        Assert.Null(_env.Get<Store>().GetArtifactByKey("conversation:claude:c2"));
        Assert.Single(Directory.GetFiles(V("Knowledge"), "*.md", SearchOption.AllDirectories));
    }
}
