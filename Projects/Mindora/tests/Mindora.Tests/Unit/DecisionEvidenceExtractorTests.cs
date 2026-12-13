using Mindora.Core.Model;

namespace Mindora.Tests.Unit;

public sealed class DecisionEvidenceExtractorTests
{
    private static RetrievedChunk Evidence(string text) => new()
    {
        ChunkId = 42, SourceId = 7, SourceUri = "synthetic:meeting-1", Title = "Synthetic meeting",
        Section = "Decisions", Text = text, Status = EvidenceStatus.Unverified
    };

    [Fact]
    public void Explicit_approval_has_subject_speaker_time_and_provenance()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[2026-12-10T10:00:00Z] [user] I approve the dashboard proposal.")]));
        Assert.Equal(DecisionPolarity.Approved, d.Polarity);
        Assert.Contains("dashboard proposal", d.Subject);
        Assert.Equal("user", d.Speaker);
        Assert.Equal(DateTimeOffset.Parse("2026-12-10T10:00:00Z"), d.Time);
        Assert.Equal("synthetic:meeting-1", d.SourceUri);
        Assert.Contains("I approve", d.SupportingText);
    }

    [Fact]
    public void Explicit_rejection_retains_negative_polarity()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[user] I do not approve the dashboard proposal.")]));
        Assert.Equal(DecisionPolarity.Rejected, d.Polarity);
    }

    [Fact]
    public void Conditional_approval_retains_condition()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[user] I approve the dashboard proposal, subject to security review.")]));
        Assert.Equal(DecisionPolarity.Approved, d.Polarity);
        Assert.Contains("subject to security review", d.Condition);
    }

    [Fact]
    public void Pronoun_resolves_to_single_explicit_recent_subject()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[assistant-suggestion] I recommend adding the dashboard proposal.\n[user] I approve it.")]));
        Assert.Equal(DecisionPolarity.Approved, d.Polarity);
        Assert.False(d.IsAmbiguous);
        Assert.Contains("dashboard", d.Subject);
    }

    [Fact]
    public void Pronoun_without_clear_antecedent_is_unresolved()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[user] I approve it.")]));
        Assert.Equal(DecisionPolarity.Unresolved, d.Polarity);
        Assert.True(d.IsAmbiguous);
    }

    [Fact]
    public void Pronoun_after_multiple_possible_subjects_is_unresolved()
    {
        var d = Assert.Single(DecisionEvidenceExtractor.Extract([Evidence("[user] We discussed the dashboard proposal and migration project.\n[user] I approve it.")]));
        Assert.Equal(DecisionPolarity.Unresolved, d.Polarity);
        Assert.True(d.IsAmbiguous);
    }

    [Fact]
    public void Later_same_speaker_approval_links_but_does_not_remove_prior_rejection()
    {
        var d = DecisionEvidenceExtractor.Extract([Evidence(
            "[2026-12-09T10:00:00Z] [user] I reject the dashboard proposal.\n" +
            "[2026-12-10T10:00:00Z] [user] I now approve the dashboard proposal.")]);
        Assert.Equal(2, d.Count);
        Assert.Equal(DecisionPolarity.Rejected, d[0].Polarity);
        Assert.Equal(DecisionPolarity.Approved, d[1].Polarity);
        Assert.Equal(d[0].Sequence, d[1].SupersedesSequence);
        Assert.False(d[1].IsConflicting);
    }

    [Fact]
    public void Distinct_subjects_in_one_transcript_remain_separate()
    {
        var d = DecisionEvidenceExtractor.Extract([Evidence("[user] I reject the dashboard proposal, but approve the transcript submission.")]);
        Assert.Equal(2, d.Count);
        Assert.Equal(DecisionPolarity.Rejected, d[0].Polarity);
        Assert.Equal(DecisionPolarity.Approved, d[1].Polarity);
        Assert.NotEqual(d[0].Subject, d[1].Subject);
    }

    [Fact]
    public void Transcript_submission_approval_does_not_change_proposal_rejection()
    {
        var d = DecisionEvidenceExtractor.Extract([Evidence("[user] I reject the dashboard proposal, but approve the transcript submission for this test.")]);
        Assert.Contains(d, x => x.Polarity == DecisionPolarity.Rejected && x.Subject.Contains("dashboard", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(d, x => x.Polarity == DecisionPolarity.Approved && x.Subject.Contains("transcript", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Opposing_speakers_remain_conflicting_and_provenanced()
    {
        var d = DecisionEvidenceExtractor.Extract([Evidence(
            "[2026-12-09T10:00:00Z] [user] I approve the dashboard proposal.\n" +
            "[2026-12-10T10:00:00Z] [meeting-participant] I reject the dashboard proposal.")]);
        Assert.Equal(2, d.Count);
        Assert.All(d, x => Assert.True(x.IsConflicting));
        Assert.Equal("user", d[0].Speaker);
        Assert.Equal("meeting-participant", d[1].Speaker);
        Assert.All(d, x => Assert.Equal("synthetic:meeting-1", x.SourceUri));
    }

    [Fact]
    public void No_decision_statement_produces_no_decision_evidence()
    {
        Assert.Empty(DecisionEvidenceExtractor.Extract([Evidence("The notes discuss dashboard layout. No approval decision is recorded.")]));
    }
}
