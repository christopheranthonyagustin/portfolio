using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

public class QueryRouterTests
{
    [Theory]
    [InlineData("\"durable queue with leases\"", RetrievalStrategy.DirectLookup)]
    [InlineData("show #automation notes", RetrievalStrategy.DirectLookup)]
    [InlineData("open note Jarvis Home", RetrievalStrategy.DirectLookup)]
    [InlineData("What does README.md say about setup?", RetrievalStrategy.DirectLookup)]
    [InlineData("How did I configure the Qdrant collection?", RetrievalStrategy.Hybrid)]
    [InlineData("Which projects are connected to Jarvis Home?", RetrievalStrategy.Graph)]
    [InlineData("Compare the deduplication approach in Mindora with the one in Jarvis and explain the trade-offs across both projects", RetrievalStrategy.Agentic)]
    [InlineData("What changed? Why did the backup fail? Who approved it?", RetrievalStrategy.Agentic)]
    [InlineData("what is a monad", RetrievalStrategy.NoRetrieval)]
    [InlineData("What is the system architecture?", RetrievalStrategy.Hybrid)]
    [InlineData("What is the API integration status?", RetrievalStrategy.Hybrid)]
    [InlineData("What is the migration status?", RetrievalStrategy.Hybrid)]
    [InlineData("What are the outstanding project issues?", RetrievalStrategy.Hybrid)]
    [InlineData("What are the project risks?", RetrievalStrategy.Hybrid)]
    [InlineData("What decisions were made previously?", RetrievalStrategy.Hybrid)]
    [InlineData("What is the implementation status?", RetrievalStrategy.Hybrid)]
    public void Routes_to_least_expensive_adequate_strategy(string q, RetrievalStrategy expected)
    {
        Assert.Equal(expected, QueryRouter.Route(q).Strategy);
    }

    [Fact]
    public void General_question_mentioning_a_known_note_is_not_answered_without_retrieval()
    {
        var r = QueryRouter.Route("what is Mindora", q => q.Contains("Mindora"));
        Assert.Equal(RetrievalStrategy.Hybrid, r.Strategy);
    }
}

public class FusionTests
{
    private static RetrievedChunk C(long id, string text, string retriever, double? dense = null) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = "t" + id, Retriever = retriever, DenseScore = dense };

    [Fact]
    public void Rrf_rewards_items_found_by_both_retrievers()
    {
        var dense = new List<RetrievedChunk> { C(1, "a", "dense", 0.9), C(2, "b", "dense", 0.8) };
        var lex = new List<RetrievedChunk> { C(2, "b", "lexical"), C(3, "c", "lexical") };
        var fused = Fusion.ReciprocalRank([dense, lex]);
        Assert.Equal(2, fused[0].ChunkId);
        Assert.Equal("dense+lexical", fused[0].Retriever);
    }

    [Fact]
    public void Rerank_prefers_term_coverage_and_penalizes_outdated_sources()
    {
        var a = C(1, "qdrant collection configuration with cosine distance", "lexical");
        var b = C(2, "qdrant collection configuration with cosine distance", "lexical") with { Status = EvidenceStatus.Outdated };
        var c = C(3, "bananas", "lexical");
        var r = Fusion.Rerank("qdrant collection configuration", Fusion.ReciprocalRank([new List<RetrievedChunk> { c, b, a }]));
        Assert.Equal(1, r[0].ChunkId);
        Assert.True(r.First(x => x.ChunkId == 3).Score < r.First(x => x.ChunkId == 1).Score);
        Assert.All(r, x => Assert.InRange(x.Score, 0, 1));
    }
}

internal sealed class ScriptedRetriever(Func<string, List<RetrievedChunk>> hits) : IRetriever
{
    public int Calls;
    public bool DenseAvailable => true;
    public Task<List<RetrievedChunk>> HybridAsync(string q, int k, CancellationToken ct) { Calls++; return Task.FromResult(hits(q)); }
    public Task<List<RetrievedChunk>> DirectLookupAsync(string q, int k, CancellationToken ct) { Calls++; return Task.FromResult(hits(q)); }
    public Task<List<RetrievedChunk>> GraphAsync(string q, int k, CancellationToken ct) { Calls++; return Task.FromResult(hits(q)); }
}

public class QueryEngineTests
{
    private static RetrievedChunk Ev(long id, string text, double score = 0.8, string title = "Note") =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title + id, SourceUri = $"file:note{id}.md", Score = score };

    [Fact]
    public async Task No_evidence_yields_explicit_insufficient_evidence()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ => []), null, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.True(a.InsufficientEvidence);
        Assert.Contains("Insufficient evidence", a.Text);
        Assert.Empty(a.Citations);
    }

    [Fact]
    public async Task Low_relevance_hits_are_graded_out()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "unrelated", 0.01)]), null, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.True(a.InsufficientEvidence);
    }

    [Fact]
    public async Task Extractive_answer_cites_evidence_when_no_llm()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "The backup schedule runs nightly at 02:00 using the mindora backup command.")]), null, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.False(a.InsufficientEvidence, string.Join(" | ", a.Trace));
        Assert.Equal("extractive", a.Generator);
        Assert.Contains("[1]", a.Text);
        Assert.Single(a.Citations);
        Assert.True(a.GroundingValidated);
    }

    [Fact]
    public async Task Weakly_related_evidence_does_not_answer_unsupported_achievement_question()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ =>
            [Ev(1, "Personal experience must not be invented.")]), null, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("What personal employment achievements has the candidate demonstrated?", default);

        Assert.True(answer.InsufficientEvidence);
        Assert.False(answer.GroundingValidated);
        Assert.Equal("extractive-unverified", answer.Generator);
        Assert.Contains("insufficient topic coverage", Assert.Single(answer.Trace.Where(t => t.Contains("insufficient topic coverage"))));
        Assert.DoesNotContain("achieved", answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Topic_supported_question_remains_answerable_without_chat()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ =>
            [Ev(1, "The documented technology stack uses .NET 8, WPF, and SQLite.")]), null, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("Which technology stack is documented?", default);

        Assert.False(answer.InsufficientEvidence);
        Assert.Equal("extractive", answer.Generator);
        Assert.Contains("technology stack", answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Llm_answer_with_valid_citations_is_accepted()
    {
        var chat = new FakeChat((sys, p) => sys == QueryEngine.ClaimVerifierInstructions
            ? "{\"supported\":true,\"unsupported_claims\":[]}"
            : "The backup schedule runs nightly at 02:00 [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "The backup schedule runs nightly at 02:00 using the mindora backup command.")]), chat, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.Equal("llm:fake-chat", a.Generator);
        Assert.True(a.GroundingValidated);
    }

    [Fact]
    public async Task Hallucinated_or_out_of_range_citations_fall_back_to_extractive()
    {
        var chat = new FakeChat((sys, p) => "The backup runs on a Kubernetes cluster in Frankfurt every Sunday [3].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "The backup schedule runs nightly at 02:00 using the mindora backup command.")]), chat, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.Equal("extractive-unverified", a.Generator);
        Assert.False(a.GroundingValidated);
        Assert.True(a.InsufficientEvidence);
        Assert.Contains(a.Trace, t => t.Contains("claim gate rejected"));
        Assert.Equal("fabricated-citation", a.Diagnostics.Stage);
        Assert.Contains("Frankfurt", a.Diagnostics.Draft);
        Assert.NotEmpty(a.Diagnostics.GroundingIssues);
    }

    [Fact]
    public async Task Claim_gate_rejection_keeps_the_draft_and_the_claim_checks_in_diagnostics()
    {
        var chat = new FakeChat((sys, p) => "The backup schedule runs nightly at 04:30 using the mindora backup command [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "The backup schedule runs nightly at 02:00 using the mindora backup command.")]), chat, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        // Final remediation 2026-12-14 (P1): the contradicted draft is still rejected and recorded; the answer is now the
        // contradicting source sentence itself, checked by the same gate, instead of excerpts only. The wrong time never appears.
        Assert.Equal("source-statements", a.Generator);
        Assert.Equal("claim-contradicted", a.Diagnostics.OverriddenStage);
        Assert.Contains(a.Diagnostics.Rejections, r => r.Contains("claim-contradicted"));
        Assert.DoesNotContain("04:30", a.Text);
        Assert.Contains("02:00", a.Text);
        Assert.Contains("04:30", a.Diagnostics.Draft);
        Assert.Contains(a.Diagnostics.ClaimChecks, c => c.Contains("Contradicted"));
    }

    [Fact]
    public async Task Verbatim_llm_answer_is_accepted_without_a_model_verifier()
    {
        var chat = new FakeChat((sys, p) => "The backup schedule runs nightly at 02:00 using the mindora backup command [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, "The backup schedule runs nightly at 02:00 using the mindora backup command.")]), chat, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("How did I configure the backup schedule?", default);
        Assert.True(a.GroundingValidated, a.Diagnostics.Reason);
        Assert.Equal("accepted", a.Diagnostics.Stage);
        Assert.Equal(1, a.LlmCalls);
    }

    [Fact]
    public void Grounding_validator_detects_unsupported_claims()
    {
        var ctx = new List<RetrievedChunk> { Ev(1, "The receiver binds only to 127.0.0.1 and requires a bearer token.") };
        Assert.True(QueryEngine.ValidateGrounding("The receiver binds only to 127.0.0.1 and requires a bearer token [1].", ctx).Valid);
        Assert.False(QueryEngine.ValidateGrounding("The receiver exposes a public GraphQL endpoint on port 8080 for partners [1].", ctx).Valid);
        Assert.False(QueryEngine.ValidateGrounding("The receiver binds only to 127.0.0.1 and requires a bearer token.", ctx).Valid);
    }

    [Fact]
    public async Task Original_false_approval_scope_confusion_fails_closed()
    {
        const string query = "What date did the user approve the dashboard suggestion?";
        const string transcript = "[2026-12-10T02:00:01Z] [assistant-suggestion] I recommend adding a dashboard. " +
            "[2026-12-10T02:00:03Z] [user] I do not approve that suggestion yet. " +
            "[2026-12-10T02:00:05Z] [user] For this test only, approve one controlled transcript submission.";
        var chat = new FakeChat((system, prompt) => "The user approved the dashboard suggestion on 2026-12-10 02:00 UTC [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Ev(1, transcript)]), chat, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync(query, default);

        Assert.True(answer.InsufficientEvidence);
        Assert.False(answer.GroundingValidated);
        Assert.Equal("extractive-unverified", answer.Generator);
        Assert.DoesNotContain("approved the dashboard suggestion on", answer.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not verify", answer.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task Directly_supported_approval_claim_passes_claim_verification()
    {
        var chat = new FakeChat((system, _) => system == QueryEngine.ClaimVerifierInstructions
            ? "{\"supported\":true,\"unsupported_claims\":[]}"
            : "The user approved the dashboard suggestion [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ =>
            [Ev(1, "[user] I approve the dashboard suggestion.")]), chat, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("Did the user approve the dashboard suggestion?", default);

        Assert.False(answer.InsufficientEvidence);
        Assert.True(answer.GroundingValidated);
        Assert.Contains("approved the dashboard suggestion", answer.Text, StringComparison.OrdinalIgnoreCase);
        var decision = Assert.Single(answer.Decisions);
        Assert.Equal(DecisionPolarity.Approved, decision.Polarity);
        Assert.Contains("dashboard", decision.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("file:note1.md", decision.SourceUri);
        Assert.Contains(answer.Trace, t => t.Contains("claim-level grounding validation passed", StringComparison.Ordinal));
        Assert.Equal("accepted", answer.Diagnostics.Stage);
    }

    [Fact]
    public async Task Draft_with_an_unsupported_time_fails_closed()
    {
        var chat = new FakeChat((system, _) => "The backup schedule runs nightly at 03:15 [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ =>
            [Ev(1, "The backup schedule runs nightly at 02:00.")]), chat, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("When does the backup schedule run?", default);

        // Final remediation 2026-12-14 (P1): the unsupported time is still never accepted; the answer is the source's own
        // sentence (02:00), which passed the same claim gate.
        Assert.DoesNotContain("03:15", answer.Text);
        Assert.Contains("02:00 [1]", answer.Text);
        Assert.Equal("source-statements", answer.Generator);
        Assert.Equal("claim-contradicted", answer.Diagnostics.OverriddenStage);
    }

    [Fact]
    public async Task Agentic_loop_is_bounded_by_retrieval_budget()
    {
        var retriever = new ScriptedRetriever(_ => []); // never finds anything → would retry forever without budgets
        var budgets = new AgenticOptions { MaxIterations = 3, MaxRetrievalCalls = 5, MaxLlmCalls = 2, TimeBudgetSeconds = 30 };
        var engine = new QueryEngine(retriever, null, new RetrievalOptions(), budgets);
        var a = await engine.AskAsync("Compare the backup design and the restore design across all my projects and explain the trade-offs", default, RetrievalStrategy.Agentic);
        Assert.True(a.InsufficientEvidence);
        Assert.True(retriever.Calls <= 5, $"retrieval calls {retriever.Calls}");
        Assert.True(a.Iterations <= 3);
    }

    [Fact]
    public async Task Agentic_loop_bounds_llm_calls_and_merges_subquery_evidence()
    {
        var chat = new FakeChat((sys, p) => sys == QueryEngine.ClaimVerifierInstructions
            ? "{\"supported\":true,\"unsupported_claims\":[]}"
            : sys.Contains("decompose") ? "backup design\nrestore design" : sys.Contains("Rewrite") ? "backup" : "Backups are zipped with a manifest [1]. Restore verifies hashes first [2].");
        var retriever = new ScriptedRetriever(q => q.Contains("restore", StringComparison.OrdinalIgnoreCase)
            ? [Ev(2, "Restore verifies hashes first and keeps a pre-restore safety copy.")]
            : q.Contains("backup", StringComparison.OrdinalIgnoreCase) ? [Ev(1, "Backups are zipped with a manifest of SHA-256 hashes.")] : []);
        var budgets = new AgenticOptions { MaxLlmCalls = 3 };
        var engine = new QueryEngine(retriever, chat, new RetrievalOptions(), budgets);
        var a = await engine.AskAsync("Compare the backup design with the restore design and explain the trade-offs", default, RetrievalStrategy.Agentic);
        Assert.False(a.InsufficientEvidence, a.Diagnostics.Stage + ": " + a.Diagnostics.Reason);
        Assert.True(chat.Calls <= 3);
        Assert.Equal(2, a.Citations.Select(c => c.ChunkId).Distinct().Count());
    }

    [Fact]
    public async Task Conflicting_evidence_is_reported()
    {
        var engine = new QueryEngine(new ScriptedRetriever(_ =>
        [
            Ev(1, "The production release version is 2.1 and it ships on 2026-12-01 to all users."),
            Ev(2, "The production release version is 2.3 and it ships on 2026-12-15 to all users.")
        ]), null, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("Which release version ships to users?", default);
        Assert.NotEmpty(a.Conflicts);
        Assert.Contains("conflicting", a.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Opposite_polarity_conflict_is_reported_with_both_sources_and_fails_closed()
    {
        var first = Ev(1, "Mindora retrieval HTTP API is used for production queries; the CLI is retained for administration.") with { SourceId = 10, SourceUri = "file:architecture-current.md" };
        var second = Ev(2, "Mindora retrieval HTTP API is not used for production queries; the CLI is not retained for administration.") with { SourceId = 20, SourceUri = "file:architecture-review.md" };
        var engine = new QueryEngine(new ScriptedRetriever(_ => [first, second]), null, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("Is the Mindora retrieval HTTP API used for production queries?", default, RetrievalStrategy.Hybrid);

        Assert.NotEmpty(answer.Conflicts);
        Assert.Contains(answer.Conflicts, c => c.Contains("file:architecture-current.md", StringComparison.Ordinal));
        Assert.Contains(answer.Conflicts, c => c.Contains("file:architecture-review.md", StringComparison.Ordinal));
        Assert.True(answer.InsufficientEvidence);
        Assert.False(answer.GroundingValidated);
        Assert.Contains("Conflicting evidence", answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Consistent_and_explicitly_outdated_sources_are_not_reported_as_current_conflicts()
    {
        var current = Ev(1, "The Mindora retrieval HTTP API is used for production queries.", title: "Architecture") with
        { SourceId = 10, SourceUri = "file:architecture-current.md" };
        var consistent = Ev(2, "The Mindora retrieval HTTP API is used for production queries.", title: "Architecture") with
        { SourceId = 20, SourceUri = "file:architecture-confirmation.md" };
        var outdated = Ev(3, "The Mindora retrieval HTTP API is not used for production queries.", title: "Architecture") with
        { SourceId = 30, SourceUri = "file:architecture-outdated.md", Status = EvidenceStatus.Outdated };

        Assert.Empty(QueryEngine.FindConflicts([current, consistent]));
        Assert.Empty(QueryEngine.FindConflicts([current, outdated]));
    }

    [Fact]
    public async Task General_questions_do_not_trigger_retrieval()
    {
        var retriever = new ScriptedRetriever(_ => [Ev(1, "x")]);
        var a = await new QueryEngine(retriever, null, new RetrievalOptions(), new AgenticOptions()).AskAsync("what is a monad", default);
        Assert.Equal(RetrievalStrategy.NoRetrieval, a.Route.Strategy);
        Assert.Equal(0, retriever.Calls);
    }

    [Fact]
    public void Uncited_but_supported_sentences_get_citations_and_unsupported_ones_do_not()
    {
        var ctx = new List<RetrievedChunk>
        {
            Ev(1, "Backups run nightly and keep fourteen copies of the SQLite database."),
            Ev(2, "The receiver binds only to 127.0.0.1 and requires a bearer token."),
        };
        var (text, n) = QueryEngine.AttachCitations("The receiver binds only to 127.0.0.1 and requires a bearer token. The moon is made of green cheese and orbits Mars slowly.", ctx);
        Assert.Equal(1, n);
        Assert.Contains("bearer token [2].", text);
        Assert.DoesNotContain("Mars slowly [", text);
        Assert.False(QueryEngine.ValidateGrounding(text, ctx).Valid); // the unsupported, uncited claim fails validation
        var (already, m) = QueryEngine.AttachCitations("Backups run nightly and keep fourteen copies [1].", ctx);
        Assert.Equal(0, m);
        Assert.Equal("Backups run nightly and keep fourteen copies [1].", already);
        // A citation written after the full stop belongs to that sentence: no duplicate is added.
        var (after, k) = QueryEngine.AttachCitations("Backups run nightly and keep fourteen copies. [1]", ctx);
        Assert.Equal(0, k);
        Assert.True(QueryEngine.ValidateGrounding(after, ctx).Valid);
    }
}
