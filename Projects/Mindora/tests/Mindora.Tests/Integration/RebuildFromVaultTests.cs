using Mindora.Core.Conversations;
using Mindora.Core.Knowledge;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Knowledge;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>Obsidian is the store: the index can be rebuilt from the vault alone, with a new, empty database. Synthetic data.</summary>
public class RebuildFromVaultTests : IDisposable
{
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }
    private TestEnv NewEnv() { var e = new TestEnv(); _envs.Add(e); return e; }

    private static void CopyDir(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, true);
        }
    }

    [Fact]
    public async Task A_new_database_rebuilds_the_index_from_notes_transcripts_records_and_reconciliation_notes()
    {
        // The first install: a chat, a note, a record with a correction, all rendered into the vault.
        var first = NewEnv();
        first.WriteNote("Learning/Warehouse.md", "# Warehouse\n\nThe pick-to-light rollout cut picking errors by a third.");
        first.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "r1", Url = "https://claude.ai/chat/r1", Title = "Kanban board",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "How do I set work-in-progress limits on a kanban board for the dispatch team?" },
                     new CapturedTurn { Index = 1, Role = "assistant", Text = "Start with a limit of two cards per person in the dispatch column." }]
        });
        first.Get<TranscriptPublisher>().Publish("claude", "r1");
        var rec = first.Get<KnowledgeReconciler>();
        var src = new EvidenceSource("conv:claude:r1:0:user", "turn", "claude", "r1", 0, "2026-12-01T10:00:00.000Z", "conv:claude:r1");
        await rec.ApplyAsync([new ValidatedFact("employment", "Acme", "acme", "", "I joined Acme in 2020", "user", 0, "mention", null, new Dictionary<string, string> { ["start"] = "2020" })], _ => src, null, default);
        await rec.ApplyAsync([new ValidatedFact("employment", "Acme", "acme", "", "Correction: I joined Acme in 2021", "user", 0, "mention", null, new Dictionary<string, string> { ["start"] = "2021" })],
            _ => src with { SourceRef = "conv:claude:r2:0:user", Session = "conv:claude:r2" }, null, default);
        first.Get<RecordRenderer>().RenderAll();
        await first.Get<IngestionPipeline>().ScanAsync(default);
        // With its capture in the database, the transcript note is not indexed a second time.
        Assert.Equal(Mindora.Core.Model.SourceStatus.Skipped, first.Get<Store>().ListSources().Single(s => s.MindoraId?.StartsWith("conversation:transcript:") == true).Status);

        // The database is lost. A new install points at a copy of the same vault.
        var second = NewEnv();
        CopyDir(first.Vault, second.Vault);
        var (known, added) = await second.Get<IngestionPipeline>().ReprocessAllFilesAsync(default);
        Assert.Equal(0, known);
        Assert.True(added >= 4, $"{added} files");
        await second.Get<VectorIndexer>().IndexPendingAsync(default);

        var store = second.Get<Store>();
        var transcript = store.ListSources().Single(s => s.MindoraId?.StartsWith("conversation:transcript:") == true);
        Assert.Contains(transcript.Status.ToString(), new[] { "Chunked", "Indexed" });
        Assert.Contains(store.ListSources(), s => s.MindoraId?.StartsWith("reconciliation:") == true && s.Status.ToString() is "Chunked" or "Indexed");

        var retriever = second.Get<HybridRetriever>();
        Assert.Contains(await retriever.HybridAsync("work-in-progress limits kanban dispatch", 5, default), h => h.SourceId == transcript.Id);
        Assert.Contains(await retriever.HybridAsync("pick-to-light rollout picking errors", 5, default), h => h.SourceUri.Contains("warehouse", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(await retriever.HybridAsync("Acme correction 2021", 10, default), h => h.SourceUri.Contains("reconciliation", StringComparison.OrdinalIgnoreCase));

        // Running it again changes nothing in the vault and re-reads every file once more.
        var before = Directory.EnumerateFiles(second.Vault, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllText(f))).ToList();
        var (known2, added2) = await second.Get<IngestionPipeline>().ReprocessAllFilesAsync(default);
        Assert.Equal((added, 0), (known2, added2));
        Assert.Equal(before, Directory.EnumerateFiles(second.Vault, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllText(f))).ToList());
    }
}
