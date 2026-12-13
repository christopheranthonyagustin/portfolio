using Mindora.Core.Evidence;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

/// <summary>Identifier normalization, the short-query rule, result-level dedup and Evidence Intelligence (synthetic TEST data).</summary>
public class EvidenceAndQueryTests
{
    private static RetrievedChunk C(long id, string text, EvidenceStatus status = EvidenceStatus.Unverified, SourceKind kind = SourceKind.VaultNote, string? uri = null, string title = "TEST note") =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title, Kind = kind, Status = status, SourceUri = uri ?? $"file:projects/test/n{id}.md", Score = 1.0 / id };

    [Theory]
    [InlineData("BGE-M3", "bge m3")]
    [InlineData("bge-m3", "bge m3")]
    [InlineData("BGE M3", "bge m3")]
    [InlineData("M3", "m3")]
    [InlineData("V2", "v2")]
    [InlineData("GPT-6", "gpt 6")]
    [InlineData(".NET 10", "net 10")]
    [InlineData("Qdrant 1.20.3", "qdrant 1.20.3")]
    [InlineData("SQLite FTS5", "fts5")]
    [InlineData("what is m3", "m3")]
    public void Technical_identifiers_are_kept_whole_with_their_equivalent_forms(string query, string canonical)
    {
        var q = QueryNormalizer.Normalize(query);
        var id = Assert.Single(q.Identifiers);
        Assert.Equal(canonical, id.Canonical);
        Assert.Equal(query, q.Original);
    }

    [Fact]
    public void A_state_word_opposite_to_the_source_and_an_address_are_checked()
    {
        var src = new[] { C(50, "TEST. Knowledge extraction stays off in production until accepted. The receiver listens on 127.0.0.1:47821.", kind: SourceKind.Document) };
        Assert.Equal(ClaimStatus.Contradicted, ClaimVerifier.Verify("Is extraction enabled?", "Knowledge extraction is enabled in production.", src).Claims[0].Status);
        Assert.NotEqual(ClaimStatus.Unsupported, ClaimVerifier.Verify("Which port?", "The receiver listens on 127.0.0.1:47821.", src).Claims[0].Status);
        Assert.NotEqual(AuditOutcome.Accept, ClaimVerifier.Verify("Which port?", "The receiver listens on port 8080.", src).Outcome);
    }

    [Fact]
    public void A_question_term_found_in_no_indexed_source_cannot_be_answered_from_the_vault()
    {
        var notes = new[] { C(30, "TEST. Mindora stores vectors in Qdrant; my notes cover the setup.", kind: SourceKind.Document) };
        var rarity = new TermRarity(1000, new Dictionary<string, long> { ["mindora"] = 900, ["store"] = 50, ["vectors"] = 40, ["pinecone"] = 0,
            ["capital"] = 3, ["mongolia"] = 0, ["according"] = 200, ["notes"] = 400 });
        var pine = EvidenceAssessor.Assess("Does Mindora store its vectors in Pinecone?", notes, rarity: rarity);
        Assert.Equal(EvidenceSufficiency.Insufficient, pine.Sufficiency);
        Assert.Contains(pine.Reasons, r => r.Contains("pinecone"));
        var mongolia = EvidenceAssessor.Assess("What is the capital of Mongolia according to my notes?", notes, rarity: rarity);
        Assert.Equal(EvidenceSufficiency.NoRelevantEvidence, mongolia.Sufficiency);
        // Without rarity data the old rule applies: some terms are covered, so it is not "no evidence".
        Assert.NotEqual(EvidenceSufficiency.NoRelevantEvidence, EvidenceAssessor.Assess("What is the capital of Mongolia according to my notes?", notes).Sufficiency);
    }

    [Fact]
    public void Rarity_weighting_ranks_the_passage_with_the_specific_term_above_one_that_repeats_the_common_word()
    {
        var common = C(40, "TEST. Mindora Mindora overview of Mindora components.") with { Score = 0.9 };
        var specific = C(41, "TEST. The embedding model is bge-m3.") with { Score = 0.8 };
        var rarity = new TermRarity(1000, new Dictionary<string, long> { ["embedding"] = 20, ["model"] = 300, ["mindora"] = 900 });
        var ranked = Fusion.Rerank("Which embedding model does Mindora use?", [common, specific], rarity: rarity);
        Assert.Equal(41, ranked[0].ChunkId);
    }

    [Fact]
    public void Identifier_forms_match_each_other_but_not_longer_tokens()
    {
        var t = QueryNormalizer.Normalize("BGE-M3").Terms.Single();
        Assert.True(QueryNormalizer.Contains("we use bge-m3 here", t));
        Assert.True(QueryNormalizer.Contains("we use bge m3 here", t));
        Assert.True(QueryNormalizer.Contains("we use bgem3 here", t));
        var m3 = QueryNormalizer.Normalize("m3").Terms.Single();
        Assert.True(QueryNormalizer.Contains("bge-m3", m3));
        Assert.False(QueryNormalizer.Contains("an m35 mount", m3));
        Assert.Empty(QueryNormalizer.Normalize("the 3 options in 2026").Identifiers);
    }

    [Fact]
    public void Short_query_rule_rejects_semantic_neighbours_without_the_term_and_leaves_long_queries_alone()
    {
        var hits = new List<RetrievedChunk> { C(1, "Embeddings use bge-m3."), C(2, "The aircon is a Midea unit."), C(3, "An M35 mount.") };
        var kept = RetrievalQuality.ApplyShortQueryFloor(QueryNormalizer.Normalize("m3"), hits, out var rejected);
        Assert.Equal([1L], kept.Select(k => k.ChunkId));
        Assert.Equal(2, rejected);
        var longQ = RetrievalQuality.ApplyShortQueryFloor(QueryNormalizer.Normalize("which embedding model does the retrieval pipeline use"), [.. hits], out var none);
        Assert.Equal(3, longQ.Count);
        Assert.Equal(0, none);
    }

    [Fact]
    public void Duplicates_share_one_slot_prefer_the_original_and_conflicting_versions_stay_apart()
    {
        const string text = "TEST. The receiver listens on localhost and accepts captures from the browser extension after pairing with a token.";
        var backup = C(1, text, uri: "file:projects/test/backups/restore-point-1/receiver.md");
        var original = C(2, text, uri: "file:projects/test/receiver.md");
        var changed = C(3, text.Replace("localhost", "localhost port 47900"), uri: "file:projects/old/receiver.md");
        var changed2 = C(4, text.Replace("localhost", "localhost port 47821"), uri: "file:projects/new/receiver.md");
        var r = RetrievalQuality.CollapseDuplicates([backup, original, changed, changed2], 0.85, out var collapsed);
        Assert.Equal(1, collapsed);
        Assert.Equal(2, r[0].ChunkId);                                   // the original, not the backup, in the first slot
        Assert.Contains(r[0].AlsoIn!, a => a.Contains("restore-point"));
        Assert.Contains(r, x => x.ChunkId == 3);
        Assert.Contains(r, x => x.ChunkId == 4);                         // 47900 vs 47821: a conflict, both kept
    }

    // ---------------- Evidence Intelligence ----------------

    private static readonly RetrievedChunk Doc = C(10, "TEST. The Mindora receiver listens on port 47821. It accepts captures only after pairing.", EvidenceStatus.Verified, SourceKind.Document, "file:projects/test/receiver.pdf", "Receiver spec");

    [Fact]
    public void A_claim_stated_in_a_verified_document_is_verified_and_the_answer_accepted()
    {
        var a = ClaimVerifier.Verify("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 47821 [chunk:10].", [Doc]);
        Assert.Equal(ClaimStatus.Verified, Assert.Single(a.Claims).Status);
        Assert.Equal(AuditOutcome.Accept, a.Outcome);
        Assert.Equal(EvidenceSufficiency.Sufficient, a.Evidence.Sufficiency);
    }

    [Fact]
    public void A_different_figure_is_contradicted_and_the_answer_rejected()
    {
        var a = ClaimVerifier.Verify("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 47900.", [Doc]);
        Assert.Equal(ClaimStatus.Contradicted, a.Claims[0].Status);
        Assert.Equal(AuditOutcome.RejectAndRegenerate, a.Outcome);
    }

    [Fact]
    public void Opposite_polarity_is_contradicted()
    {
        var a = ClaimVerifier.Verify("Does the receiver accept captures before pairing?", "The receiver accepts captures without pairing.", [C(11, "TEST. The receiver does not accept captures without pairing.", EvidenceStatus.Verified, SourceKind.Document)]);
        Assert.Equal(ClaimStatus.Contradicted, a.Claims[0].Status);
    }

    [Fact]
    public void A_claim_one_source_states_and_another_negates_is_supported_with_a_disclosure()
    {
        var a = ClaimVerifier.Verify("Which embedding model?", "Mindora uses bge-m3 for embeddings through Ollama.",
            [C(20, "TEST. Mindora runs Ollama with bge-m3 for embeddings.", kind: SourceKind.Document), C(21, "TEST. Mindora does not use bge-m3 for embeddings.", kind: SourceKind.Document)]);
        Assert.Equal(ClaimStatus.Supported, a.Claims[0].Status);
        Assert.Contains(a.Claims[0].Issues, i => i.Contains("states otherwise"));
        // A degraded-mode table row describes a case; it does not contradict the claim.
        var row = ClaimVerifier.Verify("Which embedding model?", "Mindora uses bge-m3 for embeddings through Ollama.",
            [C(22, "| Ollama / bge-m3 | No embeddings for Mindora. Lexical retrieval only. |", kind: SourceKind.Document)]);
        Assert.NotEqual(ClaimStatus.Contradicted, row.Claims[0].Status);
    }

    [Fact]
    public void An_unsupported_claim_and_a_claim_going_beyond_the_source_are_flagged()
    {
        var a = ClaimVerifier.Verify("Which port does the Mindora receiver listen on?",
            "The Mindora receiver listens on port 47821. It was written in Rust by an external contractor in Singapore. The receiver accepts captures after pairing with encrypted biometric tokens.", [Doc]);
        Assert.Equal(ClaimStatus.Unsupported, a.Claims[1].Status);
        Assert.Equal(ClaimStatus.PartiallySupported, a.Claims[2].Status);
        Assert.Contains(a.Claims[2].Issues, i => i.Contains("beyond the source"));
        // Roadmap 1.4: two of three claims go beyond the source, so the draft is not accepted even with qualification.
        Assert.Equal(AuditOutcome.RejectAndRegenerate, a.Outcome);
    }

    [Fact]
    public void A_fabricated_citation_and_a_citation_that_does_not_support_the_sentence_are_caught()
    {
        var other = C(12, "TEST. Backups run nightly at 02:00.", EvidenceStatus.Verified, SourceKind.Document);
        var fake = ClaimVerifier.Verify("Which port?", "The Mindora receiver listens on port 47821 [7].", [Doc, other]);
        Assert.Contains(fake.Claims[0].Issues, i => i.Contains("not among the retrieved evidence"));
        Assert.Equal(AuditOutcome.RejectAndRegenerate, fake.Outcome);
        var wrong = ClaimVerifier.Verify("Which port?", "The Mindora receiver listens on port 47821 [chunk:12].", [Doc, other]);
        Assert.Contains(wrong.Claims[0].Issues, i => i.Contains("cited source does not support"));
    }

    [Fact]
    public void Support_only_from_outdated_disputed_or_ai_conversation_sources_is_qualified()
    {
        var outdated = ClaimVerifier.Verify("Which port?", "The Mindora receiver listens on port 47821.", [C(13, "TEST. The Mindora receiver listens on port 47821.", EvidenceStatus.Outdated)]);
        Assert.Contains(outdated.Claims[0].Issues, i => i.Contains("Outdated"));
        Assert.NotEqual(AuditOutcome.Accept, outdated.Outcome);
        var ai = ClaimVerifier.Verify("Which port?", "The Mindora receiver listens on port 47821.",
            [C(14, "TEST. The Mindora receiver listens on port 47821.", kind: SourceKind.ConversationTurn, uri: "conv:chatgpt:x:1:assistant")]);
        Assert.Contains(ai.Claims[0].Issues, i => i.Contains("AI conversation"));
        Assert.Equal("ai_conversation", ai.Evidence.Items[0].Authority);
        Assert.NotEqual(EvidenceSufficiency.Sufficient, ai.Evidence.Sufficiency);
    }

    [Fact]
    public void Disputed_or_conflicting_sources_make_the_evidence_conflicting_and_are_disclosed()
    {
        var r = EvidenceAssessor.Assess("Mindora receiver port", [Doc, C(15, "TEST. The Mindora receiver listens on port 47900.", EvidenceStatus.Disputed)]);
        Assert.Equal(EvidenceSufficiency.Conflicting, r.Sufficiency);
        Assert.Contains(r.Items, i => i.Notes.Any(n => n.StartsWith("disputed")));
        var a = ClaimVerifier.Verify("Mindora receiver port", "The Mindora receiver listens on port 47821.", [Doc, C(15, "TEST. The Mindora receiver listens on port 47900.", EvidenceStatus.Disputed)]);
        Assert.Contains(a.Issues, i => i.Contains("conflicting evidence"));
        // A Disputed mark on an unrelated passage is disclosed, but does not make the evidence Conflicting.
        var marked = EvidenceAssessor.Assess("Mindora receiver port", [Doc, C(16, "TEST. Mindora receiver notes about the extension port settings page.", EvidenceStatus.Disputed)]);
        Assert.NotEqual(EvidenceSufficiency.Conflicting, marked.Sufficiency);
        Assert.Contains(marked.PossibleConflicts, p => p.Contains("Disputed"));
    }

    [Fact]
    public void Relevant_but_insufficient_and_irrelevant_evidence_lead_to_abstention()
    {
        var partial = EvidenceAssessor.Assess("receiver port and backup encryption algorithm retention policy", [Doc]);
        Assert.Equal(EvidenceSufficiency.Insufficient, partial.Sufficiency);
        Assert.Contains(partial.Reasons, r => r.StartsWith("evidence needed"));
        var none = ClaimVerifier.Verify("What is the retention policy for invoices?", "Invoices are kept for seven years.", [C(16, "TEST. The aircon is a Midea unit.")]);
        Assert.Equal(EvidenceSufficiency.NoRelevantEvidence, none.Evidence.Sufficiency);
        Assert.Equal(AuditOutcome.Abstain, none.Outcome);
        Assert.Equal(EvidenceSufficiency.NoRelevantEvidence, EvidenceAssessor.Assess("anything", []).Sufficiency);
    }

    [Fact]
    public void An_ambiguous_question_is_never_sufficient_and_an_unsupported_conclusion_is_marked()
    {
        Assert.NotEqual(EvidenceSufficiency.Sufficient, EvidenceAssessor.Assess("what about it?", [Doc]).Sufficiency);
        var a = ClaimVerifier.Verify("Can I deploy?", "The receiver listens on port 47821. Therefore the deployment is approved by the security team.", [Doc]);
        var conclusion = a.Claims.Single(c => c.Type == "inference");
        Assert.Contains(conclusion.Issues, i => i.Contains("conclusion the evidence does not state"));
    }

    [Fact]
    public void Evidence_items_keep_provenance_classification_and_freshness()
    {
        var info = new Dictionary<long, SourceInfo> { [10] = new("2026-12-01T00:00:00Z", "2026-12-02T00:00:00Z", 3) };
        var item = EvidenceAssessor.Assess("receiver port", [Doc], info, DateTimeOffset.Parse("2026-12-13T00:00:00Z")).Items.Single();
        Assert.Equal(("primary_document", "recent", 3, "2026-12-02T00:00:00Z"), (item.Authority, item.Freshness, item.Version, item.Ingested));
        Assert.Contains("verified_fact", item.Classification);
        Assert.Equal("Document", item.SourceType);
        Assert.Equal("Verified", item.Status);
    }
}
