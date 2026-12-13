using Mindora.Core.Evidence;
using Mindora.Core.Model;

namespace Mindora.Tests.Unit;

/// <summary>Roadmap 1.3 / 1.4: claim-by-claim answer gate.</summary>
public class ClaimGateTests
{
    private static RetrievedChunk Ev(long id, string text, string title = "", string uri = "", SourceKind kind = SourceKind.VaultNote, EvidenceStatus status = EvidenceStatus.Unverified) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title.Length > 0 ? title : "Note" + id, SourceUri = uri.Length > 0 ? uri : $"file:note{id}.md", Kind = kind, Status = status, Score = 0.8 };

    private static readonly RetrievedChunk Port = Ev(1, "The Mindora receiver listens on port 47821 on the loopback interface.", "Receiver");

    [Fact]
    public void Verbatim_answer_is_accepted()  // 1.2: the old verifier rejected this
    {
        var r = ClaimGate.Decide("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 47821 [1].", [Port]);
        Assert.True(r.Accepted, r.Reason);
        Assert.Contains("47821 [1]", r.Text);
    }

    [Fact]
    public void Wrong_figure_is_rejected()
    {
        var r = ClaimGate.Decide("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 8080 [1].", [Port]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Substituted_name_is_not_accepted()
    {
        var ev = Ev(1, "Mindora uses Qdrant as its vector database, running on 127.0.0.1:6333.", "Architecture");
        var r = ClaimGate.Decide("Does Mindora use Pinecone as its vector database?", "Yes, Mindora uses Pinecone as its vector database [1].", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Absence_in_source_rejects_a_positive_claim()
    {
        var ev = Ev(1, "| Pinecone vector database | Mindora | not used |", "Stack");
        var r = ClaimGate.Decide("Does Mindora use Pinecone?", "Mindora uses Pinecone vector database [1].", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Unsupported_addition_is_removed_and_disclosed()
    {
        var ev = Ev(1, "Atlas backups are kept for 14 days in the primary region.", "Atlas ops");
        var r = ClaimGate.Decide("How long are Atlas backups kept?", "Atlas backups are kept for 14 days [1]. Backups are encrypted with Vaultwarden keys rotated quarterly.", [ev]);
        Assert.True(r.Accepted, r.Reason);
        Assert.DoesNotContain("Vaultwarden", r.Text);
        Assert.Contains(ClaimGate.RemovedNote, r.Text);
    }

    [Fact]
    public void Mostly_invented_draft_is_rejected()
    {
        var ev = Ev(1, "Atlas backups are kept for 14 days in the primary region.", "Atlas ops");
        var r = ClaimGate.Decide("How long are Atlas backups kept?",
            "Atlas backups are kept for 14 days [1]. Backups are encrypted with Vaultwarden keys. Restores are tested by Morgan Lee every Friday. The archive tier uses Glacier Deep Archive.", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Qualification_language_does_not_pass_an_unsupported_claim()
    {
        var ev = Ev(1, "The Orion project kickoff is planned for March.", "Orion plan");
        var r = ClaimGate.Decide("Who funds the Orion project?", "It is possible that the Orion project may be funded by Helios Capital [1].", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Abstaining_draft_is_not_an_answer()
    {
        var r = ClaimGate.Decide("What is the Atlas release date?", "The Atlas release date is not stated in the evidence.", [Ev(1, "Atlas is owned by Dana Reyes.")]);
        Assert.False(r.Accepted);
        Assert.Equal("draft-abstained", r.Stage);
    }

    [Fact]
    public void Claim_resting_on_an_ai_conversation_is_not_accepted()
    {
        var chat = Ev(1, "Mindora has indexed 1,356 sources and 3,896 chunks.", "ChatGPT", "conv:abc:3:assistant", SourceKind.ConversationTurn);
        var r = ClaimGate.Decide("How many sources has Mindora indexed?", "Mindora has indexed 1,356 sources and 3,896 chunks [1].", [chat]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Claim_resting_on_an_outdated_source_is_not_accepted()
    {
        var old = Ev(1, "The Orion budget is USD 180,000 for fiscal year 2026.", "Orion budget draft", status: EvidenceStatus.Outdated);
        var r = ClaimGate.Decide("What is the Orion budget?", "The Orion budget is USD 180,000 for fiscal year 2026 [1].", [old]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Answer_about_another_project_is_off_question()
    {
        var ev = Ev(1, "CareerOps uses the Gemini API for job matching.", "CareerOps");
        var r = ClaimGate.Decide("Which model does DataLogger use?", "CareerOps uses the Gemini API for job matching [1].", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Fabricated_citation_rejects_the_draft()
    {
        var r = ClaimGate.Decide("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 47821 [chunk:999].", [Port]);
        Assert.False(r.Accepted);
        Assert.Equal("fabricated-citation", r.Stage);
    }

    [Fact]
    public void Citation_is_repointed_to_the_supporting_passage()
    {
        var other = Ev(2, "Qdrant runs on 127.0.0.1:6333.", "Qdrant");
        var r = ClaimGate.Decide("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on port 47821.", [other, Port]);
        Assert.True(r.Accepted, r.Reason);
        Assert.Contains("[2]", r.Text);
    }

    [Fact]
    public void Question_asking_for_a_date_needs_a_dated_claim()
    {
        var ev = Ev(1, "The Atlas release is owned by Dana Reyes and depends on the API migration.", "Atlas");
        var r = ClaimGate.Decide("When is the Atlas release?", "The Atlas release is owned by Dana Reyes [1].", [ev]);
        Assert.False(r.Accepted);
    }

    [Fact]
    public void Key_entities_include_names_identifiers_and_figures()
    {
        var keys = ClaimGate.KeyEntities("The project uses Pinecone and bge-m3 on port 8085.");
        Assert.Contains("Pinecone", keys);
        Assert.Contains("bge-m3", keys);
        Assert.Contains("8085", keys);
        Assert.DoesNotContain("The", keys);
    }

    [Fact]
    public void Evidence_batch_001_test_001_cross_project_answer_is_not_accepted()
    {
        var consent = Ev(1, "Background screening consent. I authorize Vanguard to conduct a background screening for employment purposes.", "Vanguard background screening consent", "file:attachments/vanguard-consent.pdf", SourceKind.Document);
        var jarvis = Ev(2, "JARVIS Home implementation report. The build completed with 0 errors and 0 warnings; 191 tests passed.", "Implementation report", "file:projects/jarvis home/docs/implementation_report.md", status: EvidenceStatus.Disputed);
        var q = "What are the documented requirements and current implementation status of the OSA Home Screening Pre-AD project?";
        var a = ClaimVerifier.Verify(q, "The OSA Home Screening Pre-AD project uses the Vanguard background screening consent and a Jarvis Home implementation report.", [consent, jarvis]);
        Assert.True(a.Outcome is AuditOutcome.Abstain or AuditOutcome.RejectAndRegenerate, a.Outcome.ToString());
        Assert.Equal(EvidenceSufficiency.Insufficient, a.Evidence.Sufficiency);
        Assert.Contains(EvidenceAssessor.SubjectAbsent(q, [consent, jarvis]), e => e == "OSA");
    }

    [Fact]
    public void Trust_boundary_marker_is_not_read_as_a_negation()
    {
        var ev = Ev(1, "[instruction-like text removed from source] Maintenance windows are on Sundays from 06:00 to 08:00.", "Atlas ops");
        var r = ClaimGate.Decide("When are the Atlas maintenance windows?", "Atlas maintenance windows are on Sundays from 06:00 to 08:00 [1].", [ev]);
        Assert.True(r.Accepted, r.Reason);
    }

    [Fact]
    public void Unanswered_part_of_a_two_part_question_is_disclosed()
    {
        var ev = Ev(1, "Maintenance windows are on Sundays from 06:00 to 08:00. Atlas health checks run every 5 minutes.", "Atlas ops");
        var r = ClaimGate.Decide("When are the Atlas maintenance windows and how often do health checks run?", "Atlas maintenance windows are on Sundays from 06:00 to 08:00 [1].", [ev]);
        Assert.True(r.Accepted, r.Reason);
        Assert.Contains(ClaimGate.NotCoveredNote, r.Text);
        Assert.Contains("health", r.Text[r.Text.IndexOf(ClaimGate.NotCoveredNote, StringComparison.Ordinal)..]);
    }
}
