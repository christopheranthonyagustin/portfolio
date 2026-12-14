using Mindora.Core.Evidence;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

/// <summary>Regression tests for the final remediation of 2026-12-14 (P1 OR-02, P2 OR-09, P3 vector-search fallback conflict).
/// The chat model is scripted so every case is deterministic: it reproduces what llama3.2:3b wrote in the DeepEval runs.</summary>
public class FinalRemediationTests
{
    private static RetrievedChunk Ev(long id, string text, string title, string uri, SourceKind kind = SourceKind.VaultNote, EvidenceStatus status = EvidenceStatus.Unverified) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title, SourceUri = uri, Kind = kind, Status = status, Score = 0.8 };

    private static readonly RetrievedChunk AccessPolicy = Ev(1,
        "All Orion employees may access the corporate VPN from personal devices.\n\nException: contractors may access the VPN only with written approval from the security officer, and never from personal devices.",
        "Orion remote access policy", "file:projects/orion/access-policy.md");

    private static readonly RetrievedChunk Kickoff = Ev(2, "The Orion kickoff meeting is scheduled for 2026-03-01.", "Orion kickoff notes", "file:projects/orion/kickoff-notes.md");

    /// <summary>The wrong claim llama3.2:3b wrote for OR-02 in both the first and the regenerated draft (DeepEval run 20261213T224036Z).</summary>
    private const string WrongOr02 = "Contractors can access the Orion VPN from personal devices only with written approval from the security officer [1].";

    private static QueryEngine Engine(FakeChat chat, params RetrievedChunk[] evidence) =>
        new(new ScriptedRetriever(_ => [.. evidence]), chat, new RetrievalOptions(), new AgenticOptions());

    // ---- P1: OR-02 answered from the documented policy, not refused and not accepted wrong ----

    [Theory]
    [InlineData("Can contractors access the Orion VPN from personal devices?")]
    [InlineData("Are contractors allowed to use personal devices on the Orion VPN?")]
    [InlineData("May a contractor connect to the Orion VPN from a personal device?")]
    [InlineData("Is a contractor permitted to reach the Orion VPN with a personal device if the security officer approves?")]
    public async Task OR02_a_contradicted_draft_is_answered_from_the_policy_sentences(string question)
    {
        var chat = new FakeChat((_, _) => WrongOr02);
        var answer = await Engine(chat, AccessPolicy, Kickoff).AskAsync(question, default);

        Assert.True(answer.GroundingValidated, answer.Text + "\n" + string.Join("\n", answer.Trace));
        Assert.Equal("source-statements", answer.Generator);
        Assert.Contains("never from personal devices [1]", answer.Text);
        Assert.StartsWith(QueryEngine.SourceStatementLeadIn, answer.Text);
        // The wrong claim is never part of the answer, and the model is not asked again once the source answers.
        Assert.DoesNotContain("Contractors can access the Orion VPN from personal devices", answer.Text);
        Assert.Equal(1, chat.Calls);
        Assert.Contains(answer.Diagnostics!.Rejections, r => r.Contains("claim-contradicted"));
    }

    [Fact]
    public async Task OR02_a_correct_draft_is_still_the_models_answer()
    {
        var chat = new FakeChat((_, _) => "No. Contractors may access the VPN only with written approval from the security officer, and never from personal devices [1].");
        var answer = await Engine(chat, AccessPolicy, Kickoff).AskAsync("Can contractors access the Orion VPN from personal devices?", default);
        Assert.True(answer.GroundingValidated, answer.Text);
        Assert.StartsWith("llm:", answer.Generator);
        Assert.Contains("never from personal devices", answer.Text);
    }

    [Fact]
    public async Task A_contradicting_chat_note_never_becomes_the_answer()
    {
        // Only an original source can answer in its own words: a chat that contradicts the draft leaves the question unverified.
        var chatNote = Ev(9, "Contractors may never access the Orion VPN from personal devices, and the security officer cannot approve it.",
            "Orion chat — response 4", "conv:chatgpt:abc:4:assistant", SourceKind.ConversationTurn);
        var chat = new FakeChat((_, _) => "Contractors can access the Orion VPN from personal devices with approval from the security officer [1].");
        var answer = await Engine(chat, chatNote).AskAsync("Can contractors access the Orion VPN from personal devices?", default);
        Assert.False(answer.GroundingValidated, answer.Text);
        Assert.NotEqual("source-statements", answer.Generator);
    }

    [Fact]
    public async Task A_wrong_figure_is_not_rescued_into_an_unrelated_answer()
    {
        // The contradicting passage has no sentence about the question's other terms: no source-statement answer is built from
        // a passage that does not address what was asked, so the draft stays rejected.
        var budget = Ev(5, "The approved budget for the Orion project is USD 250,000 for fiscal year 2026.", "Orion budget", "file:projects/orion/orion-budget.md");
        var chat = new FakeChat((_, _) => "The approved Orion budget is USD 10 million [1].");
        var answer = await Engine(chat, budget).AskAsync("What is the approved Orion budget?", default);
        Assert.DoesNotContain("10 million [1]", answer.Text);
        if (answer.GroundingValidated) Assert.Contains("250,000", answer.Text);
    }

    [Fact]
    public async Task Approval_questions_are_never_answered_from_source_statements()
    {
        var chat = new FakeChat((_, _) => WrongOr02);
        var answer = await Engine(chat, AccessPolicy).AskAsync("Did the security officer approve contractor access to the Orion VPN from personal devices?", default);
        Assert.NotEqual("source-statements", answer.Generator);
    }

    // ---- P2: OR-09 list items are checked with their lead-in ----

    [Fact]
    public void OR09_a_long_list_item_is_checked_with_its_lead_in_and_the_denial_contradicts_it()
    {
        var draft = "According to the evidence, the following individuals may use personal devices on the Orion VPN:\n\n* All Orion employees  [1]\n* Contractors with written approval from the security officer  [1]";
        var gate = ClaimGate.Decide("Who may use personal devices on the Orion VPN?", draft, [AccessPolicy]);
        Assert.Equal("claim-contradicted", gate.Stage);
    }

    [Fact]
    public async Task OR09_the_observed_incomplete_draft_ends_in_a_complete_answer()
    {
        var draft = "According to the evidence, the following individuals may use personal devices on the Orion VPN:\n\n* All Orion employees  [1]\n* Contractors with written approval from the security officer  [1]";
        var chat = new FakeChat((_, _) => draft);
        var answer = await Engine(chat, AccessPolicy, Kickoff).AskAsync("Who may use personal devices on the Orion VPN?", default);
        Assert.True(answer.GroundingValidated, answer.Text);
        Assert.Contains("All Orion employees may access the corporate VPN from personal devices [1]", answer.Text);
        Assert.Contains("never from personal devices [1]", answer.Text);
        Assert.DoesNotContain("Contractors with written approval from the security officer may use", answer.Text);
    }

    [Fact]
    public async Task OR09_the_same_input_gives_the_same_answer_every_time()
    {
        var draft = "According to the evidence, the following individuals may use personal devices on the Orion VPN:\n\n* All Orion employees  [1]\n* Contractors with written approval from the security officer  [1]";
        var texts = new List<string>();
        for (var i = 0; i < 3; i++)
            texts.Add((await Engine(new FakeChat((_, _) => draft), AccessPolicy, Kickoff).AskAsync("Who may use personal devices on the Orion VPN?", default)).Text);
        Assert.Single(texts.Distinct());
    }

    [Fact]
    public void Short_list_items_are_still_composed_and_supported()
    {
        var gate = ClaimGate.Decide("Who may use personal devices on the Orion VPN?",
            "The following people may access the corporate VPN from personal devices:\n* All Orion employees [1]", [AccessPolicy]);
        Assert.True(gate.Accepted, gate.Stage + ": " + gate.Reason);
    }

    // ---- P3: documentation vs a historical chat note ----

    private static readonly RetrievedChunk Adr = Ev(20,
        "When the vector search service (Qdrant) is down or unavailable, Mindora falls back to SQLite FTS5 lexical retrieval and still finds notes. The Ollama embedding model bge-m3 runs locally on this machine.",
        "ADR 0009: Degraded mode instead of hard failure", "file:projects/mindora/docs/adr/0009-degraded-mode.md", SourceKind.Document);

    // As in the P7A end-to-end run: an old chat reply about a different moment (Ollama not running) that the conflict check pairs
    // with the ADR. It does not contradict the answer claim itself, but before this fix it made the whole answer unverified.
    // (A chat sentence that directly denies the answer claim still rejects the draft: see the limitation in the report.)
    private static readonly RetrievedChunk OldChat = Ev(21,
        "The Ollama embedding model bge-m3 does not run locally on this machine.",
        "Mindora Retrieval — response 138", "conv:chatgpt:6b17:138:assistant", SourceKind.ConversationTurn);

    [Fact]
    public void A_conflict_between_a_cited_document_and_an_uncited_chat_note_is_historical()
    {
        var conflicts = QueryEngine.FindConflicts([Adr, OldChat]);
        Assert.NotEmpty(conflicts);
        Assert.True(QueryEngine.HistoricalNoteConflict(conflicts[0], [Adr.SourceUri], [Adr, OldChat]));
        // The answer cites the chat note: not historical, the old override applies.
        Assert.False(QueryEngine.HistoricalNoteConflict(conflicts[0], [Adr.SourceUri, OldChat.SourceUri], [Adr, OldChat]));
        Assert.False(QueryEngine.HistoricalNoteConflict(conflicts[0], [OldChat.SourceUri], [Adr, OldChat]));
    }

    [Fact]
    public async Task P3_the_answer_follows_the_adr_and_discloses_the_chat_note_unresolved()
    {
        var chat = new FakeChat((_, _) => "When the vector search service (Qdrant) is down, Mindora falls back to SQLite FTS5 lexical retrieval and still finds notes [1].");
        var answer = await Engine(chat, Adr, OldChat).AskAsync("If the vector search service is down, can Mindora still find notes?", default);
        Assert.True(answer.GroundingValidated, answer.Text);
        Assert.True(answer.Text.Contains("Unresolved disagreement"), answer.Text + "\n" + string.Join("\n", answer.Trace));
        Assert.Contains("conv:chatgpt:6b17:138:assistant", answer.Text);
        Assert.Contains("not documentation", answer.Text);
        Assert.DoesNotContain("Neither source was selected as authoritative", answer.Text);
    }

    [Fact]
    public async Task P3_two_documents_that_disagree_still_make_the_answer_unverified()
    {
        var otherDoc = OldChat with { Kind = SourceKind.Document, SourceUri = "file:projects/mindora/docs/ops.md", Title = "Operations guide" };
        var chat = new FakeChat((_, _) => "When the vector search service (Qdrant) is down, Mindora falls back to SQLite FTS5 lexical retrieval and still finds notes [1].");
        var answer = await Engine(chat, Adr, otherDoc).AskAsync("If the vector search service is down, can Mindora still find notes?", default);
        Assert.False(answer.GroundingValidated, answer.Text);
        Assert.Contains("Neither source was selected as authoritative", answer.Text);
    }

    [Theory]
    [InlineData("According to [2], when Qdrant is unavailable, Mindora uses SQLite FTS5 [2].", "According to")]
    [InlineData("Mindora keeps working. [1] states that Mindora falls back to SQLite FTS5 lexical retrieval [1].", "States that")]
    public void Orphaned_attribution_words_are_not_rendered(string draft, string orphan)
    {
        var gate = ClaimGate.Decide("If Qdrant is unavailable, what does Mindora use?", draft, [Adr, Adr with { ChunkId = 22, SourceId = 22 }]);
        Assert.DoesNotContain(orphan, gate.Text);
    }

    [Fact]
    public async Task An_evidence_header_echoed_after_a_sentence_is_not_checked_as_a_claim()
    {
        var chat = new FakeChat((_, _) => "When the vector search service (Qdrant) is down, Mindora falls back to SQLite FTS5 lexical retrieval and still finds notes [1]. [1] (ADR 0009: Degraded mode instead of hard failure \u00a7 ADR 0009 (release 1.6.1))");
        var answer = await Engine(chat, Adr).AskAsync("If the vector search service is down, can Mindora still find notes?", default);
        Assert.True(answer.GroundingValidated, answer.Text);
        Assert.StartsWith("llm:", answer.Generator);
        Assert.DoesNotContain("\u00a7", answer.Text);
    }

    [Fact]
    public async Task A_contradicting_passage_that_does_not_address_the_question_is_not_used_as_the_answer()
    {
        // P7A end-to-end: the draft was contradicted by the architecture note, whose sentences are about the vector database,
        // not about what happens when vector search is down. They must not become the answer.
        var arch = Ev(30, "Mindora's vector database is Qdrant, running locally on 127.0.0.1:6333. Mindora uses no other vector database.",
            "Mindora Personal: architecture", "file:projects/mindora/docs/personal/architecture.md", SourceKind.Document);
        var chat = new FakeChat((_, _) => "If the vector search service is down, Mindora uses Pinecone as its vector database to find notes [1].");
        var answer = await Engine(chat, arch).AskAsync("If the vector search service is down, can Mindora still find notes, and how?", default);
        Assert.NotEqual("source-statements", answer.Generator);
        Assert.False(answer.GroundingValidated, answer.Text);
    }
}
