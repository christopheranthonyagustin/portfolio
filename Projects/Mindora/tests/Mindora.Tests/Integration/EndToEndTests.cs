using Microsoft.Extensions.Configuration;
using Mindora.App;
using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Operations;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

public class ConversationPublishingTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public void Useful_conversation_becomes_one_markdown_artifact_with_provenance()
    {
        Directory.CreateDirectory(Path.Combine(_env.Vault, "Projects", "Jarvis Home"));
        _env.Get<CaptureService>().Receive(Payloads.Conversation());
        var r = _env.Get<ConversationPublisher>().Publish("chatgpt", "conv-1");
        Assert.Equal("created", r.Outcome);
        Assert.Equal(ArtifactKind.TechnicalArtifact, r.Kind);
        var full = Path.Combine(_env.Vault, r.NotePath!.Replace('/', '\\'));
        var note = ObsidianParser.Parse(File.ReadAllText(full));
        Assert.Equal("conversation:chatgpt:conv-1", note.MindoraId);
        Assert.Equal("https://chatgpt.com/c/conv-1", note.Frontmatter["conversation_url"]);
        Assert.Equal("AI-generated suggestion", note.Frontmatter["evidence_status"]);
        Assert.Contains("```csharp", note.Body);
        Assert.Contains("queue-diagram.png", note.Body);
        Assert.Contains("ReferencedOnly", note.Body);
        Assert.Contains("https://sqlite.org/lang_transaction.html", note.Body);
        Assert.StartsWith("Knowledge/Technical/", r.NotePath);
        // turns are indexed for retrieval with conversation provenance
        var hits = _env.Get<Store>().LexicalSearch("durable job queue leases", 5);
        Assert.Contains(hits, h => h.Kind == SourceKind.ConversationTurn);
    }

    [Fact]
    public void Re_capturing_the_same_conversation_creates_no_duplicate_artifact()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var first = pub.Publish("chatgpt", "conv-1");
        cs.Receive(Payloads.Conversation());
        var second = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("unchanged", second.Outcome);
        Assert.Equal(first.NotePath, second.NotePath);
        Assert.Single(Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge"), "*.md", SearchOption.AllDirectories).Where(f => !f.Contains(@"Evidence\")));
        Assert.Single(Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge", "Evidence", "Conversations", "ChatGPT"), "*.md"));
    }

    [Fact]
    public void Conversation_seen_while_publishing_was_off_is_written_once_publishing_is_on_in_the_new_folder()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        _env.Options.Publishing.Enabled = false;
        cs.Receive(Payloads.Conversation());
        var dry = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("dry-run", dry.Outcome);
        Assert.False(Directory.Exists(Path.Combine(_env.Vault, "Knowledge")));

        _env.Options.Publishing.Enabled = true;
        _env.Options.Publishing.KnowledgeFolder = "Projects/Mindora/Knowledge";
        var real = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("created", real.Outcome);
        Assert.StartsWith("Projects/Mindora/Knowledge/", real.NotePath);
        Assert.True(File.Exists(Path.Combine(_env.Vault, real.NotePath!.Replace('/', '\\'))));
        Assert.Equal("unchanged", pub.Publish("chatgpt", "conv-1").Outcome);
        Assert.False(Directory.Exists(Path.Combine(_env.Vault, "Knowledge")));
    }

    [Fact]
    public void Revisited_conversation_with_new_turns_updates_the_same_note()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation());
        var first = pub.Publish("chatgpt", "conv-1");
        var p = Payloads.Conversation();
        cs.Receive(p with
        {
            Turns = [.. p.Turns, new CapturedTurn { Index = 1, Role = "user", Text = "How do I renew leases?" },
                new CapturedTurn { Index = 1, Role = "assistant", Text = "Renew the lease periodically while the job runs by updating lease_expires_at for your owner id." }]
        });
        var second = pub.Publish("chatgpt", "conv-1");
        Assert.Equal("updated", second.Outcome);
        Assert.Equal(first.NotePath, second.NotePath);
        Assert.Contains("renew leases", File.ReadAllText(Path.Combine(_env.Vault, second.NotePath!.Replace('/', '\\'))));
    }

    [Fact]
    public void Duplicate_conversation_in_another_thread_links_to_existing_artifact()
    {
        var cs = _env.Get<CaptureService>();
        var pub = _env.Get<ConversationPublisher>();
        cs.Receive(Payloads.Conversation("conv-1"));
        pub.Publish("chatgpt", "conv-1");
        cs.Receive(Payloads.Conversation("conv-2"));
        var r = pub.Publish("chatgpt", "conv-2");
        Assert.Equal("linked", r.Outcome);
        Assert.Single(Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge"), "*.md", SearchOption.AllDirectories).Where(f => !f.Contains(@"Evidence\")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge", "Evidence", "Conversations", "ChatGPT"), "*.md").Length); // each chat keeps its own evidence transcript
    }

    [Fact]
    public void Trivial_conversations_are_not_published()
    {
        _env.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "c-small", Url = "https://claude.ai/chat/c-small",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "thanks" }, new CapturedTurn { Index = 0, Role = "assistant", Text = "You're welcome!" }]
        });
        var r = _env.Get<ConversationPublisher>().Publish("claude", "c-small");
        Assert.Equal("skipped", r.Outcome);
        // No classified knowledge note; the conversation is still kept as an evidence transcript (Phase 1, F1).
        Assert.Empty(Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge"), "*.md", SearchOption.AllDirectories).Where(f => !f.Contains(@"Evidence\")));
        Assert.Equal("created", r.Transcript!.Outcome);
        Assert.StartsWith("Knowledge/Evidence/Conversations/Claude/", r.Transcript.NotePath);
    }

    [Fact]
    public void Learning_conversations_are_recorded_as_learning_not_skill()
    {
        _env.Get<CaptureService>().Receive(new CapturePayload
        {
            Provider = "gemini", ConversationId = "g-1", Url = "https://gemini.google.com/app/g-1",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "Explain how BM25 ranking works in search engines" },
                     new CapturedTurn { Index = 0, Role = "assistant", Text = "BM25 scores documents by term frequency with saturation and document length normalization. It uses the k1 parameter to control how quickly term frequency saturates and the b parameter to control how strongly long documents are penalized, and an inverse document frequency weight across the corpus." }]
        });
        var r = _env.Get<ConversationPublisher>().Publish("gemini", "g-1");
        Assert.Equal(ArtifactKind.LearningRecord, r.Kind);
        var text = File.ReadAllText(Path.Combine(_env.Vault, r.NotePath!.Replace('/', '\\')));
        Assert.Contains("not evidence of demonstrated skill", text);
        var history = File.ReadAllText(Path.Combine(_env.Vault, "Knowledge", "Learning", "Learning History.md"));
        Assert.Contains("not demonstrated skill", history);
        _env.Get<ConversationPublisher>().Publish("gemini", "g-1");
        Assert.Single(File.ReadAllLines(Path.Combine(_env.Vault, "Knowledge", "Learning", "Learning History.md")), l => l.StartsWith("- "));
    }
}

public class EndToEndTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Ingest_dedupe_index_retrieve_cite_and_publish()
    {
        // Vault notes + a document folder (PDF/DOCX/XLSX) + a duplicate copy.
        _env.WriteNote("Projects/Jarvis Home/README.md", "# Jarvis Home\n\nVoice assistant for the house. TV power is controlled with explicit wake and sleep keys, verified by state checks. Related: [[Mindora]].");
        _env.WriteNote("Projects/Mindora/Mindora.md", "# Mindora\n\nPersonal knowledge system. The capture receiver binds to 127.0.0.1 only and requires a bearer token.");
        var docs = Path.Combine(_env.Root, "docs");
        Directory.CreateDirectory(docs);
        DocFixtures.Pdf(docs, "Backup policy\nBackups are created nightly and verified with SHA-256 manifests.");
        DocFixtures.Docx(docs);
        DocFixtures.Xlsx(docs);
        File.Copy(Path.Combine(docs, "doc.pdf"), Path.Combine(docs, "doc (copy).pdf"));
        _env.Options.Ingestion.DocumentRoots.Add(docs);

        var scan = await _env.Get<IngestionPipeline>().ScanAsync(default);
        Assert.Equal(5, scan.Created);
        Assert.Equal(1, scan.Linked);
        var idx = await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        Assert.True(idx.Available);
        Assert.True(idx.Upserted > 0);
        Assert.Equal(_env.Get<Store>().Stats()["chunks"], await _env.Vectors.CountAsync(default));

        // Incremental: nothing re-embedded on a second pass.
        var embeddedBefore = _env.Embedder.TextsEmbedded;
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var idx2 = await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        Assert.Equal(0, idx2.Upserted);
        Assert.Equal(embeddedBefore, _env.Embedder.TextsEmbedded);

        var engine = _env.Get<QueryEngine>();
        var a = await engine.AskAsync("How are backups verified?", default);
        Assert.False(a.InsufficientEvidence);
        Assert.Contains(a.Citations, c => c.SourceUri.EndsWith(".pdf") && c.Page == 1); // whichever PDF copy was registered first is canonical

        var b = await engine.AskAsync("Which projects are related to Jarvis Home?", default);
        Assert.Equal(RetrievalStrategy.Graph, b.Route.Strategy);
        Assert.Contains(b.Evidence, e => e.Title == "Mindora");

        var c = await engine.AskAsync("How did I configure the quantum flux capacitor calibration?", default);
        Assert.True(c.InsufficientEvidence || c.Citations.All(x => x.Title != ""));

        var d = await engine.AskAsync("\"bearer token\"", default);
        Assert.Equal(RetrievalStrategy.DirectLookup, d.Route.Strategy);
        Assert.Contains(d.Citations, x => x.Title == "Mindora");

        // Capture → publish → appears in retrieval.
        _env.Get<CaptureService>().Receive(Payloads.Conversation());
        var jobs = _env.Get<JobProcessor>();
        await jobs.RunReadyAsync(default);
        Assert.True(Directory.GetFiles(Path.Combine(_env.Vault, "Knowledge", "Technical"), "*.md").Length == 1);
        var e = await engine.AskAsync("How do leases fence stale workers in my job queue?", default);
        Assert.Contains(e.Evidence, x => x.Kind == SourceKind.ConversationTurn);

        // Change one note: only its chunks are re-embedded.
        File.AppendAllText(Path.Combine(_env.Vault, "Projects", "Mindora", "Mindora.md"), "\n\nThe payload limit is 2 MB.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var before = _env.Embedder.TextsEmbedded;
        var idx3 = await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        Assert.True(idx3.Removed >= 1);
        Assert.InRange(_env.Embedder.TextsEmbedded - before, 1, 2);
        Assert.Equal(_env.Get<Store>().Stats()["chunks"], await _env.Vectors.CountAsync(default));
    }

    [Fact]
    public async Task Degraded_mode_without_embeddings_still_answers_lexically()
    {
        using var env = new TestEnv();
        env.WriteNote("a.md", "# Ops\nThe worker starts after Windows login through Task Scheduler.");
        await env.Get<IngestionPipeline>().ScanAsync(default);
        var indexer = new VectorIndexer(env.Get<Store>(), new FakeEmbedder(available: false), env.Vectors, env.Options, Microsoft.Extensions.Logging.Abstractions.NullLogger<VectorIndexer>.Instance);
        var r = await indexer.IndexPendingAsync(default);
        Assert.False(r.Available);
        var retriever = new HybridRetriever(env.Get<Store>(), new FakeEmbedder(available: false), env.Vectors, env.Options.Retrieval, Microsoft.Extensions.Logging.Abstractions.NullLogger<HybridRetriever>.Instance);
        var engine = new QueryEngine(retriever, null, env.Options.Retrieval, env.Options.Agentic);
        var a = await engine.AskAsync("How does the worker start after login?", default);
        Assert.False(a.InsufficientEvidence);
        Assert.Contains(a.Trace, t => t.Contains("lexical only"));
    }
}

public class RecoveryAndBackupTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Queue_survives_restart_and_interrupted_job_is_retried()
    {
        _env.Get<CaptureService>().Receive(Payloads.Conversation());
        var store = _env.Get<Store>();
        var claimed = store.ClaimNext("crashed-process", TimeSpan.FromMinutes(30));
        Assert.NotNull(claimed);

        // Simulate a restart: a brand-new service provider on the same data directory.
        using var restarted = new ServiceRestart(_env);
        var jobs = restarted.Get<JobProcessor>();
        Assert.Equal(1, restarted.Get<Store>().RecoverJobs(jobs.Owner));
        Assert.Equal(1, await jobs.RunReadyAsync(default));
        Assert.Equal(1, restarted.Get<Store>().JobCounts()["done"]);
        Assert.True(Directory.Exists(Path.Combine(_env.Vault, "Knowledge")));
    }

    [Fact]
    public async Task Backup_and_restore_round_trip_with_verification()
    {
        _env.WriteNote("a.md", "# A\nImportant knowledge about Mindora backups and restores.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        var backup = _env.Get<BackupService>();
        var zip = backup.CreateBackup();
        Assert.True(backup.Verify(zip).Ok);

        // Damage the live database state, then restore.
        var store = _env.Get<Store>();
        using (var c = store.Db.Open()) Db.Exec(c, "DELETE FROM chunks");
        Assert.Equal(0, store.Stats()["chunks"]);
        var msg = backup.Restore(zip);
        Assert.Contains("Restored", msg);
        var restored = new Store(new Db(_env.Options.DatabasePath));
        Assert.True(restored.Stats()["chunks"] > 0);
        Assert.Equal(0, restored.Stats()["vectors_synced"]); // vectors rebuilt from embedding cache
        Assert.True(restored.CountEmbeddings() > 0);
        Assert.Contains(restored.RecentAudit(5), a => a.Event == "backup.restored");
    }

    [Fact]
    public void Tampered_backup_is_refused()
    {
        var backup = _env.Get<BackupService>();
        var zip = backup.CreateBackup();
        using (var z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Update))
        {
            var e = z.GetEntry("mindora.db")!;
            e.Delete();
            using var w = new StreamWriter(z.CreateEntry("mindora.db").Open());
            w.Write("tampered");
        }
        Assert.False(backup.Verify(zip).Ok);
        Assert.Throws<InvalidOperationException>(() => backup.Restore(zip));
    }

    [Fact]
    public async Task Media_inbox_deletes_temp_file_only_after_verified_extraction()
    {
        var inbox = _env.Options.InboxPath;
        Directory.CreateDirectory(inbox);
        var good = Path.Combine(inbox, "notes.txt");
        File.WriteAllText(good, "Captured transcript text about home automation and voice control routines.");
        var bad = Path.Combine(inbox, "clip.mp3");
        File.WriteAllBytes(bad, [1, 2, 3, 4]);
        var r = await _env.Get<MediaInbox>().ProcessAsync(default);
        Assert.Equal(1, r.Processed);
        Assert.False(File.Exists(good));
        Assert.True(File.Exists(bad)); // not verified → kept
        Assert.Contains(_env.Get<Store>().RecentAudit(20), a => a.Event == "inbox.kept");
    }

    private sealed class ServiceRestart : IDisposable
    {
        private readonly Microsoft.Extensions.DependencyInjection.ServiceProvider _sp;
        public ServiceRestart(TestEnv env)
        {
            var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindora:VaultPath"] = env.Vault, ["Mindora:DataPath"] = env.Data, ["Mindora:Ingestion:ConversationSettleSeconds"] = "0", ["Mindora:Ollama:ChatModel"] = ""
            }).Build();
            var s = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(s);
            s.AddMindora(cfg);
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Mindora.Core.IEmbeddingProvider>(s, env.Embedder);
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Mindora.Core.IVectorStore>(s, env.Vectors);
            _sp = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(s);
        }
        public T Get<T>() where T : notnull => Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<T>(_sp);
        public void Dispose() => _sp.Dispose();
    }
}
