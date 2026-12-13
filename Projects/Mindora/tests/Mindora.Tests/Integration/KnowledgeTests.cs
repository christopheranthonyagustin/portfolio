using Mindora.Core;
using Mindora.Core.Conversations;
using Mindora.Core.Knowledge;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Knowledge;

namespace Mindora.Tests.Integration;

/// <summary>Phase 2: candidate validation, skill stages, extraction runs and reconciliation into evidence-linked records.</summary>
public class KnowledgeTests : IDisposable
{
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    // ---------------------------------------------------------------- validation (deterministic)

    private static readonly SourceTurn[] Turns =
    [
        new(0, "user", "I’m building Mindora with SQLite and FTS5. How does BM25 ranking work?"),
        new(1, "assistant", "BM25 ranks documents by term frequency and inverse document frequency. You have 10 years of Python experience."),
        new(2, "user", "Here is what I ran:\n```\nsqlite3 notes.db \"SELECT * FROM notes_fts WHERE notes_fts MATCH 'rag'\"\n```\nI work at Acme Corp as a backend developer since 2021."),
    ];

    private static CandidateFact Fact(string type, string name, string quote, string speaker, string? signal = null, string? project = null, Dictionary<string, string>? attrs = null) =>
        new() { Type = type, Name = name, Quote = quote, Speaker = speaker, Signal = signal, Project = project, Attributes = attrs, Claim = "c" };

    [Fact]
    public void A_quote_must_be_in_the_source_word_for_word()
    {
        var (ok, bad) = FactValidator.Validate([
            Fact("skill", "SQLite", "I'm building Mindora with SQLite and FTS5", "user"),            // typographic apostrophe in the source: still a match
            Fact("skill", "SQLite", "I am building Mindora using SQLite", "user"),                    // paraphrase: the source sentence becomes the quote
            Fact("skill", "Kubernetes", "I deploy everything with Kubernetes", "user"),               // invented: the name is in no message
        ], Turns);
        Assert.Equal(2, ok.Count);
        Assert.False(ok[0].QuoteRecovered);
        Assert.True(ok[1].QuoteRecovered);
        Assert.Equal("I'm building Mindora with SQLite and FTS5.", ok[1].Quote); // typographic quotes made plain, as for matching
        Assert.Equal("quote not found word for word in the source", Assert.Single(bad).Reason);
    }

    [Fact]
    public void The_speaker_is_the_author_of_the_quoted_turn_and_assistant_text_is_never_evidence_about_you()
    {
        var (ok, bad) = FactValidator.Validate([
            Fact("skill", "Python", "You have 10 years of Python experience", "user"),   // assistant's words credited to the user
            Fact("skill", "Python", "You have 10 years of Python experience", "assistant"),
            Fact("topic", "BM25", "BM25 ranks documents by term frequency", "assistant"),  // a topic may be quoted from the assistant
        ], Turns);
        Assert.Equal(["topic"], ok.Select(f => f.Type));
        Assert.Equal(2, bad.Count(r => r.Reason == "assistant text is not evidence about you"));
    }

    [Fact]
    public void The_name_must_be_in_the_quote_and_attributes_must_be_quoted_too()
    {
        var (ok, bad) = FactValidator.Validate([
            Fact("skill", "PostgreSQL", "I'm building Mindora with SQLite and FTS5", "user"),
            Fact("employment", "Acme Corp", "I work at Acme Corp as a backend developer since 2021", "user", attrs: new() { ["organization"] = "Acme Corp", ["start"] = "2021", ["end"] = "2024" }),
        ], Turns);
        Assert.Equal("record name does not appear in the quote", Assert.Single(bad).Reason);
        var job = Assert.Single(ok);
        Assert.Equal(["organization", "start"], job.Attributes.Keys.Order());   // "2024" is not in the quote: dropped
    }

    [Fact]
    public void Questions_requests_and_assistant_only_topics_are_not_facts()
    {
        var (ok, bad) = FactValidator.Validate([
            Fact("profile", "BM25 ranking", "How does BM25 ranking work?", "user"),                   // a question states nothing
            Fact("activity", "Mindora", "I'm building Mindora with SQLite and FTS5", "user"),          // activities are not taken from chats
            Fact("topic", "inverse document frequency", "inverse document frequency", "assistant"),  // only in the answer
            Fact("topic", "BM25", "BM25 ranks documents by term frequency", "assistant"),            // the owner asked about BM25
        ], Turns);
        Assert.Equal(["BM25"], ok.Select(f => f.Name));
        var (p, pbad) = FactValidator.Validate([
            Fact("profile", "employer", "I work at Acme Corp as a backend developer", "user"),                                     // no value given
            Fact("profile", "employer", "I work at Acme Corp as a backend developer", "user", attrs: new() { ["value"] = "Acme Corp" }),
        ], Turns);
        Assert.Equal("profile fact without its value in the quote", Assert.Single(pbad).Reason);
        var (e, ebad) = FactValidator.Validate([
            Fact("employment", "Acme Corp", "I work at Acme Corp as a backend developer", "user"),
            Fact("employment", "sqlite3", "sqlite3 notes.db", "user"),          // not a statement about the owner
        ], Turns);
        Assert.Single(e);
        Assert.Equal("not stated by you about yourself", Assert.Single(ebad).Reason);
        Assert.Equal("Acme Corp", Assert.Single(p).Attributes["value"]);
        Assert.Equal(["a question is not a fact about you", "activities are not taken from chats", "topic only in the assistant's text"], bad.Select(r => r.Reason));
    }

    [Fact]
    public void Lines_of_a_pasted_checklist_are_not_skills_you_have()
    {
        SourceTurn[] turns =
        [
            new(0, "user", "Evaluate Obsidian as the foundation.\n\nAssess:\n\n- Markdown-based storage and portability\n- Local-first architecture\n- Scalability as the knowledge repository grows\n\n" +
                           "Pay particular attention to:\n\n1. Hybrid RAG (dense vector search + lexical/BM25 retrieval).\n2. Query routing and retrieval selection.\n3. Context assembly and token management.\n\n" +
                           "My stack:\n- Entity Framework migrations\n- Background job queues\n- Windows services\n\nI use Docker every day."),
        ];
        var (ok, bad) = FactValidator.Validate([
            Fact("skill", "Local-first architecture", "Local-first architecture", "user"),                         // checklist line: rejected
            Fact("skill", "query routing", "Query routing and retrieval selection.", "user"),                     // numbered checklist line: rejected
            Fact("skill", "Hybrid RAG", "Hybrid RAG (dense vector search + lexical/BM25 retrieval).", "user"),    // a specific term: kept
            Fact("skill", "Scalability", "Scalability as the knowledge repository grows", "user"),                // one word: kept
            Fact("skill", "Background job queues", "Background job queues", "user"),                             // the owner's own list: kept
            Fact("skill", "Docker", "I use Docker every day.", "user"),                                           // a sentence: kept
        ], turns);
        Assert.Equal(["Hybrid RAG", "Scalability", "Background job queues", "Docker"], ok.Select(f => f.Name));
        Assert.Equal(2, bad.Count(r => r.Reason == "a line of a pasted list or checklist is not a skill you have"));
        Assert.Equal(2, bad.Count);
    }

    [Fact]
    public void Skill_signals_are_kept_only_when_the_turn_shows_them()
    {
        var (ok, _) = FactValidator.Validate([
            Fact("skill", "FTS5", "I'm building Mindora with SQLite and FTS5", "user", signal: "practice"),                  // no code in that turn
            Fact("skill", "SQLite", "sqlite3 notes.db", "user", signal: "practice"),                                          // code block: kept
            Fact("skill", "SQLite", "I'm building Mindora with SQLite", "user", signal: "project-use", project: "Mindora"),   // project named in the turn
            Fact("skill", "BM25", "How does BM25 ranking work?", "user", signal: "structured"),                               // no course: a question
        ], Turns);
        Assert.Equal(["question", "practice", "project-use", "question"], ok.Select(f => f.Signal));
    }

    // ---------------------------------------------------------------- stages

    [Fact]
    public void Skill_stages_follow_the_evidence_rules()
    {
        StageEvidence U(string signal, string session = "c1", string? project = null) => new("user", signal, "turn", session, project);
        Assert.Equal(SkillStage.None, StageRules.Compute([new("assistant", "practice", "turn", "c1", null)]));
        Assert.Equal(SkillStage.Discovered, StageRules.Compute([U("question")]));
        Assert.Equal(SkillStage.Exploring, StageRules.Compute([U("question"), U("mention", "c2")]));
        Assert.Equal(SkillStage.Learning, StageRules.Compute([U("structured")]));
        Assert.Equal(SkillStage.Practiced, StageRules.Compute([U("structured"), U("practice")]));
        Assert.Equal(SkillStage.Applied, StageRules.Compute([U("practice"), U("project-use", project: "Mindora")]));
        // Implemented, Demonstrated and Achievement verified need a document; a chat saying so is not enough.
        Assert.Equal(SkillStage.Discovered, StageRules.Compute([U("implemented")]));
        Assert.Equal(SkillStage.Implemented, StageRules.Compute([new("document", "implemented", "file", "f1", null)]));
        Assert.Equal(SkillStage.Demonstrated, StageRules.Compute([new("document", "published", "file", "f1", null)]));
        Assert.Equal(SkillStage.AchievementVerified, StageRules.Compute([new("document", "certificate", "file", "f1", null)]));
    }

    // ---------------------------------------------------------------- extraction parsing

    [Fact]
    public void Model_replies_are_read_leniently_and_long_messages_are_windowed()
    {
        Assert.Null(KnowledgeExtractor.Parse("no json here"));
        Assert.Empty(KnowledgeExtractor.Parse("{\"facts\": []}")!);
        var f = Assert.Single(KnowledgeExtractor.Parse("Sure! {\"facts\":[{\"type\":\"skill\",\"name\":\"Go\",\"quote\":\"x\",\"speaker\":\"user\",\"attributes\":{\"year\":2021,\"year\":2022,\"bad\":{}}}]}")!);
        Assert.Equal("2021", f.Attributes!["year"]);
        var windows = KnowledgeExtractor.Windows([new(0, "user", new string('a', 2500)), new(1, "assistant", new string('b', 5000))], 1000).ToList();
        Assert.True(windows.All(w => w.Length <= 1000 + 40));
        Assert.Equal(KnowledgeExtractor.AssistantChars, windows.Sum(w => w.Count(ch => ch == 'b')));
    }

    // ---------------------------------------------------------------- end to end with a scripted model

    private TestEnv Env(Func<string, string> reply)
    {
        var env = new TestEnv(chat: new FakeChat((_, prompt) => reply(prompt)));
        _envs.Add(env);
        return env;
    }

    private static CapturePayload Chat(string id, params (string Role, string Text)[] turns) => new()
    {
        Provider = "chatgpt", ConversationId = id, Url = $"https://chatgpt.com/c/{id}", Title = id, Browser = "test",
        Turns = turns.Select((t, i) => new CapturedTurn { Index = i, Role = t.Role, Text = t.Text }).ToList()
    };

    private static string J(params object[] facts) => System.Text.Json.JsonSerializer.Serialize(new { facts });

    [Fact]
    public async Task Extraction_creates_records_with_quoted_evidence_and_is_not_repeated_for_an_unchanged_chat()
    {
        var env = Env(_ => J(
            new { type = "skill", name = "SQLite", quote = "I use SQLite for Mindora", speaker = "user", signal = "mention", claim = "uses SQLite" },
            new { type = "skill", name = "Rust", quote = "Rust is fast", speaker = "user", signal = "mention", claim = "invented" }));
        env.Get<CaptureService>().Receive(Chat("k1", ("user", "I use SQLite for Mindora. What is WAL mode?"), ("assistant", "WAL mode lets readers and writers work at once.")));
        var svc = env.Get<KnowledgeService>();
        var r = await svc.ExtractConversationAsync("chatgpt", "k1", default);
        Assert.Equal(("ok", 2, 1, 1), (r.Outcome, r.Candidates, r.Accepted, r.Rejected));
        var rec = Assert.Single(env.Get<KnowledgeReconciler>().Active());
        Assert.Equal(("skill", "SQLite", "Discovered"), (rec.Type, rec.Name, rec.Stage));
        using (var c = env.Get<Store>().Db.Open())
        {
            Assert.Equal("conv:chatgpt:k1:0:user", Db.Scalar<string>(c, "SELECT source_ref FROM record_evidence"));
            Assert.Equal("I use SQLite for Mindora", Db.Scalar<string>(c, "SELECT quote FROM record_evidence"));
        }
        Assert.Equal("unchanged", (await svc.ExtractConversationAsync("chatgpt", "k1", default)).Outcome);
    }

    [Fact]
    public async Task The_same_skill_in_a_later_chat_adds_evidence_to_one_record_and_raises_the_stage()
    {
        var env = Env(p => p.Contains("first chat")
            ? J(new { type = "skill", name = "FTS5", quote = "How do I use FTS5?", speaker = "user", signal = "question" })
            : J(new { type = "skill", name = "fts5", quote = "my FTS5 query", speaker = "user", signal = "practice" }));
        var cap = env.Get<CaptureService>();
        cap.Receive(Chat("a", ("user", "first chat. How do I use FTS5?"), ("assistant", "Create a virtual table.")));
        await env.Get<KnowledgeService>().ExtractConversationAsync("chatgpt", "a", default);
        cap.Receive(Chat("b", ("user", "Here is my FTS5 query:\n```sql\nSELECT * FROM t WHERE t MATCH 'x';\n```"), ("assistant", "Looks right.")));
        await env.Get<KnowledgeService>().ExtractConversationAsync("chatgpt", "b", default);

        var rec = Assert.Single(env.Get<KnowledgeReconciler>().Active());
        Assert.Equal("Practiced", rec.Stage);
        using var c = env.Get<Store>().Db.Open();
        Assert.Equal(2, Db.Scalar<int>(c, "SELECT COUNT(*) FROM record_evidence WHERE record_id=$r", ("$r", rec.Id)));
        Assert.Contains("stage-changed", Db.Query(c, "SELECT kind FROM record_events WHERE record_id=$r", r => r.GetString(0), ("$r", rec.Id)));
    }

    [Fact]
    public async Task A_conflicting_date_goes_to_the_review_queue_and_neither_value_is_overwritten()
    {
        var env = Env(p => p.Contains("2021")
            ? J(new { type = "employment", name = "Acme", quote = "I joined Acme in 2021", speaker = "user", attributes = new { start = "2021" } })
            : J(new { type = "employment", name = "Acme", quote = "I joined Acme in 2022", speaker = "user", attributes = new { start = "2022" } }));
        var cap = env.Get<CaptureService>();
        cap.Receive(Chat("j1", ("user", "I joined Acme in 2021 as a developer."), ("assistant", "Nice.")));
        cap.Receive(Chat("j2", ("user", "I joined Acme in 2022, I think."), ("assistant", "Noted.")));
        var svc = env.Get<KnowledgeService>();
        await svc.ExtractConversationAsync("chatgpt", "j1", default);
        var r = await svc.ExtractConversationAsync("chatgpt", "j2", default);

        Assert.StartsWith("contradiction", Assert.Single(r.Records).Detail);
        var rec = Assert.Single(env.Get<KnowledgeReconciler>().Active());
        Assert.Equal("2021", rec.State["start"]);
        Assert.Contains(env.Get<Store>().OpenFlags(), f => f.Subject == $"record:{rec.Id}" && f.Kind == "contradiction:start" && f.Detail.Contains("2022"));
    }

    private sealed class TableEmbedder(Dictionary<string, float[]> table) : IEmbeddingProvider
    {
        public string Model => "table";
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<float[]>>(texts.Select(t => table.TryGetValue(t, out var v) ? v : [0f, 0f, 1f]).ToList());
    }

    [Fact]
    public async Task Similar_names_merge_above_the_threshold_and_go_to_review_just_below_it()
    {
        var env = new TestEnv(); _envs.Add(env);
        var rec = new KnowledgeReconciler(env.Get<Store>(), new TableEmbedder(new()
        {
            ["skill: Retrieval-Augmented Generation"] = [1f, 0f, 0f],
            ["skill: RAG pipelines"] = [0.95f, 0.31f, 0f],   // cosine ~0.95: same record
            ["skill: Search ranking"] = [0.85f, 0.53f, 0f],  // cosine ~0.85: review
        }), env.Options);
        ValidatedFact F(string name) => new("skill", name, FactValidator.NameKey(name), "", "quote " + name, "user", 0, "mention", null, new Dictionary<string, string>());
        var src = new EvidenceSource("conv:x:1:0:user", "turn", "x", "1", 0, "2026-12-06T00:00:00.000Z", "conv:x:1");
        await rec.ApplyAsync([F("Retrieval-Augmented Generation"), F("RAG pipelines"), F("Search ranking")], _ => src, null, default);

        var active = rec.Active("skill");
        Assert.Equal(2, active.Count);
        Assert.Contains(FactValidator.NameKey("RAG pipelines"), active[0].Aliases);
        Assert.Contains(env.Get<Store>().OpenFlags(), f => f.Kind == $"uncertain-merge:{active[0].Id}");
    }

    [Fact]
    public async Task Nightly_reconcile_merges_late_duplicates_without_losing_evidence()
    {
        var env = new TestEnv(); _envs.Add(env);
        var rec = new KnowledgeReconciler(env.Get<Store>(), new TableEmbedder(new() { ["skill: Docker"] = [1f, 0f, 0f], ["skill: Docker Compose"] = [0f, 1f, 0f] }), env.Options);
        ValidatedFact F(string name) => new("skill", name, FactValidator.NameKey(name), "", "about " + name, "user", 0, "question", null, new Dictionary<string, string>());
        await rec.ApplyAsync([F("Docker")], _ => new EvidenceSource("conv:x:1:0:user", "turn", "x", "1", 0, "2026-12-01T00:00:00.000Z", "conv:x:1"), null, default);
        await rec.ApplyAsync([F("Docker Compose")], _ => new EvidenceSource("conv:x:2:0:user", "turn", "x", "2", 0, "2026-12-05T00:00:00.000Z", "conv:x:2"), null, default);
        // Later the user (or a third chat) makes "docker compose" an alias of Docker.
        var docker = rec.Active("skill").Single(r => r.Name == "Docker");
        using (var c = env.Get<Store>().Db.Open())
            Db.Exec(c, "UPDATE knowledge_records SET aliases_json=$a WHERE id=$id", ("$a", "[\"docker compose\"]"), ("$id", docker.Id));

        var n = await new KnowledgeService(env.Get<Store>(), env.Get<CaptureService>(), env.Get<KnowledgeExtractor>(), rec, new FakeChat(), env.Options).NightlyAsync(default);
        Assert.Equal(1, n.Merged);
        var only = Assert.Single(rec.Active("skill"));
        Assert.Equal(("2026-12-01T00:00:00.000Z", "2026-12-05T00:00:00.000Z", "Exploring"), (only.FirstSeen, only.LastSeen, only.Stage));
        using var c2 = env.Get<Store>().Db.Open();
        Assert.Equal(2, Db.Scalar<int>(c2, "SELECT COUNT(*) FROM record_evidence WHERE record_id=$r", ("$r", only.Id)));
        // Nothing is deleted: the duplicate stays, marked merged into the older record.
        Assert.Equal(only.Id, Db.Scalar<long>(c2, "SELECT merged_into FROM knowledge_records WHERE status='merged'"));
    }

    [Fact]
    public async Task Without_a_model_nothing_is_extracted_and_the_job_does_not_fail()
    {
        var env = new TestEnv(); _envs.Add(env);
        env.Get<CaptureService>().Receive(Chat("n1", ("user", "Hello there, I use Docker."), ("assistant", "Hi.")));
        Assert.Equal("no-model", (await env.Get<KnowledgeService>().ExtractConversationAsync("chatgpt", "n1", default)).Outcome);
    }
}
