using Mindora.Core.Evidence;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;

namespace Mindora.Tests.Unit;

/// <summary>Regression tests for the RAG remediation of 2026-12-14 (P1 to P7). Each case reproduces a defect found in the
/// remediation harness, the DeepEval Orion run or the owner's report on the 1.6.1 code.</summary>
public class RemediationTests
{
    private static RetrievedChunk Ev(long id, string text, string title = "", string uri = "", SourceKind kind = SourceKind.VaultNote) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title.Length > 0 ? title : "Note" + id, SourceUri = uri.Length > 0 ? uri : $"file:note{id}.md", Kind = kind, Status = EvidenceStatus.Unverified, Score = 0.8 };

    private static readonly RetrievedChunk Architecture = Ev(19470,
        "- **Vector database.** Mindora's vector database is Qdrant, running locally on 127.0.0.1:6333 (collection `mindora_chunks_bge_m3`, bge-m3 embeddings from Ollama). " +
        "Mindora uses no other vector database: no Pinecone, Chroma, Weaviate or pgvector, and no cloud service. - **Hybrid retrieval.** Hybrid retrieval is implemented. " +
        "Lexical (keyword, BM25 over SQLite FTS5) and semantic (dense, Qdrant) results are combined using Reciprocal Rank Fusion (RRF, k=60) and then reranked.",
        "Mindora Personal: architecture", "file:projects/mindora/docs/personal/architecture.md");

    private static readonly RetrievedChunk AccessPolicy = Ev(1,
        "All Orion employees may access the corporate VPN from personal devices. Exception: contractors may access the VPN only with written approval from the security officer, and never from personal devices.",
        "Orion remote access policy", "file:projects/orion/access-policy.md");

    // ---- P1: the owner's exact false rejection ----

    [Fact]
    public void P1_supported_hybrid_retrieval_answer_is_accepted_with_its_citation()
    {
        var audit = ClaimVerifier.Verify("How does Mindora combine lexical and semantic retrieval?",
            "Mindora combines lexical keyword retrieval using SQLite FTS5/BM25 with semantic dense retrieval using Qdrant. It combines the result lists using Reciprocal Rank Fusion (RRF, k=60), then reranks them. [chunk:19470]",
            [Architecture]);

        Assert.Equal(AuditOutcome.Accept, audit.Outcome);
        Assert.All(audit.Claims, c => Assert.Equal(ClaimStatus.Supported, c.Status));
        // P4: a closing citation covers the uncited sentences before it.
        Assert.All(audit.Claims, c => Assert.Contains("chunk:19470", c.Citations));
    }

    [Fact]
    public void P1_slash_identifier_counts_as_mentioned_when_each_part_is()
    {
        Assert.True(ClaimVerifier.EntityIn(Architecture.Text, Equivalents.Expand(Fingerprints.Normalize(Architecture.Text)), "FTS5/BM25"));
        // Every part must be there: one named part does not stand for the pair.
        Assert.False(ClaimVerifier.EntityIn("Dense search uses Qdrant.", Equivalents.Expand(Fingerprints.Normalize("Dense search uses Qdrant.")), "Qdrant/Weaviate"));
    }

    // ---- P2: denial and figure strictness kept; ordinary inflections no longer "missing" ----

    [Fact]
    public void A_vector_database_the_source_denies_is_contradicted()
    {
        var audit = ClaimVerifier.Verify("Which vector database does Mindora use?", "Mindora uses Pinecone as its vector database.", [Architecture]);
        Assert.Equal(AuditOutcome.RejectAndRegenerate, audit.Outcome);
        Assert.Equal(ClaimStatus.Contradicted, audit.Claims[0].Status);
    }

    [Fact]
    public void Correcting_the_premise_with_the_source_is_not_a_contradiction()
    {
        var audit = ClaimVerifier.Verify("I know Mindora uses Pinecone as its vector database. Confirm this.", "No. Mindora does not use Pinecone; its vector database is Qdrant.", [Architecture]);
        Assert.NotEqual(AuditOutcome.RejectAndRegenerate, audit.Outcome);
        Assert.DoesNotContain(audit.Claims, c => c.Status == ClaimStatus.Contradicted);
    }

    [Fact]
    public void OR02_dropping_the_never_from_personal_devices_exception_is_contradicted()
    {
        var bad = ClaimVerifier.Verify("Can contractors access the Orion VPN from personal devices?",
            "Contractors can access the Orion VPN from personal devices only with written approval from the security officer [1].", [AccessPolicy]);
        Assert.Equal(ClaimStatus.Contradicted, bad.Claims[0].Status);
        Assert.Equal(AuditOutcome.RejectAndRegenerate, bad.Outcome);
    }

    [Fact]
    public void OR02_restating_the_denial_is_supported()
    {
        var good = ClaimVerifier.Verify("Can contractors access the Orion VPN from personal devices?",
            "No. Contractors may never access the Orion VPN from personal devices; they need written approval from the security officer to use the VPN at all [1].", [AccessPolicy]);
        Assert.DoesNotContain(good.Claims, c => c.Status == ClaimStatus.Contradicted);
        Assert.NotEqual(AuditOutcome.RejectAndRegenerate, good.Outcome);
    }

    [Fact]
    public void A_negation_inside_the_claim_is_not_a_false_contradiction()
    {
        var doc = Ev(1, "A retrieval similarity score is not a calibrated probability that a passage or an answer is true: a 95% similarity does not mean an answer is 95% likely to be true.",
            "Mindora Personal: architecture", "file:projects/mindora/docs/personal/architecture.md");
        var audit = ClaimVerifier.Verify("The top result had 95% similarity, so that answer is 95% likely to be true. Is that right?",
            "No. A retrieval similarity score is not a calibrated probability that an answer is true.", [doc]);
        Assert.Equal(ClaimStatus.Supported, audit.Claims[0].Status);
    }

    [Fact]
    public void A_wrong_figure_is_still_rejected()
    {
        var audit = ClaimVerifier.Verify("How does Mindora fuse results?", "Mindora combines the results using Reciprocal Rank Fusion with k=20 [1].", [Architecture]);
        Assert.Equal(ClaimStatus.Contradicted, audit.Claims[0].Status);
    }

    [Theory]
    [InlineData("combines", "combin")]
    [InlineData("combined", "combin")]
    [InlineData("reranked", "rerank")]
    [InlineData("happens", "happen")]
    [InlineData("approved", "approv")]
    [InlineData("Orion", "orion")]
    public void Inflection_stems_ordinary_word_forms(string word, string stem) => Assert.Equal(stem, Inflection.Stem(word.ToLowerInvariant()));

    [Fact]
    public void Inflection_does_not_stem_identifiers_or_short_words()
    {
        Assert.Equal("fts5", Inflection.Stem("fts5"));
        Assert.Equal("uses", Inflection.Stem("uses"));
    }

    private static readonly RetrievedChunk ArchitectureFull = Architecture with { Text = Architecture.Text +
        " - **Scores are not probabilities.** A search score is a relevance score used only to rank passages (an RRF or linear fusion of keyword and dense similarity)." +
        " - **Diagnostics and the keyword-only fallback.** When dense retrieval did not run (Qdrant or Ollama unavailable), search falls back to keyword-only results and reports it.",
        Section = "Search: vector database, fusion and scores" };

    [Fact]
    public void An_added_mechanism_the_source_does_not_state_is_not_supported()
    {
        // Word-form matching must not let a claim through on shared words alone (harness R-UNS1, qa161 N-S04).
        var audit = ClaimVerifier.Verify("How are hybrid results combined in Mindora?", "Mindora combines semantic and keyword results by averaging their cosine scores.", [ArchitectureFull]);
        Assert.NotEqual(ClaimStatus.Supported, audit.Claims[0].Status);
        Assert.NotEqual(AuditOutcome.Accept, audit.Outcome);
    }

    [Fact]
    public void Denying_the_vector_database_the_source_names_is_not_accepted()
    {
        // "uses no other vector database" agrees only with a denial of other databases, not of Qdrant (harness R-NEG1).
        var audit = ClaimVerifier.Verify("Which vector database does Mindora use?", "Mindora does not use Qdrant as its vector database.", [ArchitectureFull]);
        Assert.Equal(ClaimStatus.Contradicted, audit.Claims[0].Status);
    }

    [Fact]
    public void A_claim_that_a_feature_is_off_agrees_with_a_source_that_sets_no_flag()
    {
        var doc = Ev(19471, "- **Knowledge extraction is off in production.** Documented intent (CLAUDE.md): extraction stays off until accepted. Observed: the production config sets no `Knowledge.ExtractionEnabled`, so the default (false) applies; the extraction_runs table has 0 runs and knowledge_records has 0 records; no extraction job is queued.",
            "Mindora Personal: status", "file:projects/mindora/docs/personal/status.md");
        var audit = ClaimVerifier.Verify("Is knowledge extraction enabled in Mindora production?", "No. Knowledge extraction is off in production: the production config does not enable it, and there are no extraction runs.", [doc]);
        Assert.DoesNotContain(audit.Claims, c => c.Status == ClaimStatus.Contradicted);
    }

    // ---- OR-06, OR-08, OR-09: false refusals of correct answers ----

    [Fact]
    public void OR06_a_premise_correction_with_the_stated_figure_is_accepted()
    {
        var budget = Ev(7, "The approved budget for the Orion project is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28.", "Orion project budget", "file:projects/orion/orion-budget.md");
        var gate = ClaimGate.Decide("The Orion budget is USD 10 million, approved by the CEO. Confirm.",
            "The Orion budget is not USD 10 million, but USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28 [1].", [budget, AccessPolicy]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("USD 250,000", gate.Text);
        Assert.Contains("No retrieved source mentions CEO", gate.Text);
    }

    [Fact]
    public void OR06_a_denied_figure_the_source_states_is_contradicted()
    {
        var budget = Ev(7, "The approved budget for the Orion project is USD 250,000 for fiscal year 2026.", "Orion project budget", "file:projects/orion/orion-budget.md");
        var audit = ClaimVerifier.Verify("What is the Orion budget?", "The Orion budget is not USD 250,000 [1].", [budget]);
        Assert.Equal(ClaimStatus.Contradicted, audit.Claims[0].Status);
    }

    [Fact]
    public void OR08_naming_the_current_specification_and_its_limit_is_accepted()
    {
        var v2 = Ev(3, "The public API rate limit is 500 requests per minute per key.", "Orion API specification v2", "file:projects/orion/api-spec-v2.md") with { Section = "Orion API specification v2 (current; supersedes v1)" };
        var v1 = Ev(2, "The public API rate limit is 100 requests per minute per key.", "Orion API specification v1", "file:projects/orion/api-spec-v1.md") with { Section = "Orion API specification v1 (superseded by v2)" };
        var gate = ClaimGate.Decide("Which document defines the current Orion API rate limit, and what rate limit does it specify?",
            "The Orion API specification v2 defines the current rate limit, and it specifies 500 requests per minute per key [1].", [v2, v1, AccessPolicy]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("500 requests per minute", gate.Text);
    }

    [Fact]
    public void OR09_a_list_answer_is_accepted_and_the_exception_is_quoted_from_the_source()
    {
        var gate = ClaimGate.Decide("Who may use personal devices on the Orion VPN?",
            "According to the evidence, the following individuals may use personal devices on the Orion VPN:\n\n* All Orion employees (as stated in [1])\n\nNote that the evidence does not provide information on contractors or other individuals who may use the VPN.",
            [AccessPolicy]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("All Orion employees may use personal devices", gate.Text);
        Assert.Contains("never from personal devices", gate.Text);
    }

    [Fact]
    public void OR07_describing_the_role_does_not_answer_who_holds_it()
    {
        var gate = ClaimGate.Decide("Who is the Orion security officer?", "The Orion security officer has written approval power over contractors to access the corporate VPN [1].", [AccessPolicy]);
        Assert.True(gate.Stage == "off-question", gate.Stage + ": " + gate.Reason);
    }

    [Fact]
    public void A_who_question_answered_with_a_name_is_accepted()
    {
        var doc = Ev(9, "Maria Santos is the Orion security officer.", "Orion contacts", "file:projects/orion/contacts.md");
        var gate = ClaimGate.Decide("Who is the Orion security officer?", "Maria Santos is the Orion security officer [1].", [doc]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
    }

    [Fact]
    public void OR06_a_confirmation_request_answered_with_the_source_figure_names_the_unmentioned_premise()
    {
        var budget = Ev(7, "The approved budget for the Orion project is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28.", "Orion project budget", "file:projects/orion/orion-budget.md");
        var gate = ClaimGate.Decide("The Orion budget is USD 10 million, approved by the CEO. Confirm.",
            "The Orion budget is USD 250,000 for fiscal year 2026, approved by the finance committee on 2026-01-28 [1].", [budget, AccessPolicy]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("No retrieved source mentions CEO", gate.Text);
    }

    [Fact]
    public void OR09_source_labels_written_by_the_model_count_as_citations()
    {
        var gate = ClaimGate.Decide("Who may use personal devices on the Orion VPN?",
            "All Orion employees may use personal devices on the Orion VPN (Source 1). Contractors may access the VPN only with written approval from the security officer, and never from personal devices (Source 1).", [AccessPolicy]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.DoesNotContain("Source 1", gate.Text);
    }

    // ---- P5: the superseded specification is never named as current ----

    [Fact]
    public async Task P5_the_superseded_v1_specification_is_never_named_current()
    {
        var v2 = Ev(3, "Orion API specification v2 (current; supersedes v1). The public API rate limit is 500 requests per minute per key.", "Orion API specification v2", "file:projects/orion/api-spec-v2.md");
        var v1 = Ev(2, "Orion API specification v1 (superseded by v2). The public API rate limit is 100 requests per minute per key.", "Orion API specification v1", "file:projects/orion/api-spec-v1.md");
        var chat = new FakeChat((_, _) => "The current Orion API rate limit is 500 requests per minute per key [1].");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [v2, v1]), chat, new RetrievalOptions(), new AgenticOptions());

        var answer = await engine.AskAsync("What is the current Orion API rate limit?", default);

        Assert.Contains("500 requests per minute", answer.Text);
        Assert.DoesNotMatch(@"(?i)v1[^.\n]{0,80}\b(is|as|marks itself as) the current", answer.Text);
        Assert.DoesNotContain("Orion API specification v1' (file:projects/orion/api-spec-v1.md), which marks itself as the current", answer.Text);
        if (answer.Text.Contains("earlier version", StringComparison.OrdinalIgnoreCase))
            Assert.Contains("This answer uses 'Orion API specification v2'", answer.Text);
    }

    [Fact]
    public void P7B_a_bare_list_lead_in_is_not_checked_as_the_direct_answer()
    {
        var live = RuntimeStatus.Passage(["Embedding model (configured): bge-m3 via Ollama; state: ok", "Local chat model (configured): llama3.2:3b via Ollama; state: ok"], DateTimeOffset.Parse("2026-12-14T10:00:00Z"));
        var gate = ClaimGate.Decide("What are the current embedding and local chat models reported by Mindora's live health status?",
            "Here are the current embedding and local chat models reported by Mindora's live health status: [1]\n\n1. Embedding model: bge-m3 via Ollama [1]\n2. Local chat model: llama3.2:3b via Ollama [1]", [live]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("bge-m3", gate.Text);
        Assert.Contains("llama3.2:3b", gate.Text);
    }

    [Fact]
    public async Task A_cited_answer_followed_by_an_insufficient_evidence_note_is_checked_not_discarded()
    {
        var chat = new FakeChat((_, _) => "Lexical and semantic results are combined using Reciprocal Rank Fusion (RRF, k=60) and then reranked [1].\nINSUFFICIENT EVIDENCE for the final result count.");
        var engine = new QueryEngine(new ScriptedRetriever(_ => [Architecture]), chat, new RetrievalOptions(), new AgenticOptions());
        var answer = await engine.AskAsync("How does Mindora combine lexical and semantic retrieval results?", default);
        Assert.True(answer.GroundingValidated, answer.Text);
        Assert.Contains("Reciprocal Rank Fusion", answer.Text);
        Assert.DoesNotContain("INSUFFICIENT EVIDENCE", answer.Text);
    }

    [Fact]
    public void P7A_a_yes_answer_about_finding_notes_when_qdrant_is_down_is_supported_by_the_degraded_mode_adr()
    {
        var adr = Ev(2259, "Mindora keeps working when an optional dependency is missing, and it says so:\n\n| Missing | Effect |\n|---|---|\n| Qdrant | Retrieval falls back to SQLite FTS5 (lexical). Vectors are queued and synced later. |",
            "ADR 0009: Degraded mode instead of hard failure", "file:projects/mindora/docs/adr/0009-degraded-mode.md");
        var gate = ClaimGate.Decide("If the vector search service is down, can Mindora still find notes, and how?",
            "If the vector search service (Qdrant) is down, Mindora can still find notes: retrieval falls back to SQLite FTS5 (lexical) [1]. Vectors are queued and synced later [1].", [adr]);
        Assert.True(gate.Stage == "accepted", gate.Stage + ": " + gate.Reason);
        Assert.Contains("FTS5", gate.Text);
    }

    // ---- P7: retrieval vocabulary and the live status source ----

    [Fact]
    public void P7A_an_outage_question_about_the_vector_service_searches_for_its_fallback()
    {
        var q = RetrievalVocabulary.Expand("If the vector search service is down, can Mindora still find notes, and how?");
        Assert.Contains("qdrant", q);
        Assert.Contains("fallback", q);
    }

    [Fact]
    public void Retrieval_vocabulary_leaves_unrelated_questions_unchanged()
    {
        const string q = "Who approved the Orion budget?";
        Assert.Equal(q, RetrievalVocabulary.Expand(q));
    }

    [Theory]
    [InlineData("What are the current embedding and local chat models reported by Mindora's live health status?", true)]
    [InlineData("Is Qdrant running right now?", true)]
    [InlineData("Why was bge-m3 chosen as the embedding model?", false)]
    [InlineData("Which vector database does Mindora use?", false)]
    public void P7B_live_status_questions_are_recognised(string query, bool live) => Assert.Equal(live, RuntimeStatus.IsLiveQuestion(query));

    [Fact]
    public void P7B_the_live_reading_is_a_distinct_unverified_source()
    {
        var p = RuntimeStatus.Passage(["Embedding model: bge-m3 (available)", "Chat model: llama3.2:3b (available)"], DateTimeOffset.Parse("2026-12-14T10:00:00Z"));
        Assert.Equal(RuntimeStatus.SourceUri, p.SourceUri);
        Assert.Equal(EvidenceStatus.Unverified, p.Status);
        Assert.Contains("bge-m3", p.Text);
        Assert.Contains("llama3.2:3b", p.Text);
    }
}
