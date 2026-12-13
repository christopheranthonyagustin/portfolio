using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Publishing;

namespace Mindora.Tests.Unit;

public class PublishingPolicyTests
{
    private readonly PublishingPolicy _p = new(new PublishingOptions());

    [Theory]
    [InlineData("Christopher_Agustin_CV_MASTER.md", false, TargetClass.PortfolioAsset)]
    [InlineData("careerops-profile.md", false, TargetClass.PortfolioAsset)]
    [InlineData("Projects/christopher-tpm-portfolio/README.md", false, TargetClass.PortfolioAsset)]
    [InlineData("Projects/Jarvis Home/README.md", false, TargetClass.ProjectDoc)]
    [InlineData("Knowledge/Learning/Qdrant basics.md", true, TargetClass.GeneratedNote)]
    [InlineData("Knowledge/Learning/Qdrant basics.md", false, TargetClass.UserNote)]
    [InlineData("README.md", false, TargetClass.UserNote)]
    [InlineData("Certifications/PMI/cert.pdf", false, TargetClass.OriginalSource)]
    [InlineData("../outside.md", false, TargetClass.Forbidden)]
    public void Classifies_targets(string path, bool generated, TargetClass expected) => Assert.Equal(expected, _p.Classify(path, generated));

    [Fact]
    public void Cv_and_portfolio_assets_always_require_approval_even_for_safe_changes()
    {
        var p = new PublishingPolicy(new PublishingOptions { AutoApplySafeRefinements = true });
        Assert.Equal(PublishMode.ProposeForApproval, p.Decide("My CV.md", false, ChangeRisk.Safe).Mode);
    }

    [Fact]
    public void Project_docs_auto_apply_only_safe_changes_and_only_when_enabled()
    {
        var on = new PublishingPolicy(new PublishingOptions { AutoApplySafeRefinements = true });
        var off = new PublishingPolicy(new PublishingOptions { AutoApplySafeRefinements = false });
        Assert.Equal(PublishMode.AutoWrite, on.Decide("Projects/X/README.md", false, ChangeRisk.Safe).Mode);
        Assert.Equal(PublishMode.ProposeForApproval, on.Decide("Projects/X/README.md", false, ChangeRisk.Substantial).Mode);
        Assert.Equal(PublishMode.ProposeForApproval, off.Decide("Projects/X/README.md", false, ChangeRisk.Safe).Mode);
    }

    [Fact]
    public void Originals_are_read_only_and_generated_notes_edited_by_user_become_proposals()
    {
        Assert.Equal(PublishMode.Refuse, _p.Decide("docs/report.pdf", false, ChangeRisk.Safe).Mode);
        Assert.Equal(PublishMode.AutoWrite, _p.Decide("Knowledge/Technical/x.md", true, ChangeRisk.Safe).Mode);
        Assert.Equal(PublishMode.ProposeForApproval, _p.Decide("Knowledge/Technical/x.md", true, ChangeRisk.Safe, userEditedSinceLastPublish: true).Mode);
    }

    [Fact]
    public void Note_builder_quotes_yaml_and_sanitizes_file_names()
    {
        var md = new NoteBuilder().Front("title", "He said \"hi\": yes").Front("tags", new[] { "a/b" }).H1("T").Build();
        Assert.Contains("title: \"He said \\\"hi\\\": yes\"", md);
        Assert.Contains("  - \"a/b\"", md);
        Assert.Equal("What is C a b", NoteBuilder.SafeFileName("What is C# [a] | b?"));
        Assert.DoesNotContain("|", NoteBuilder.SafeFileName("a|b"));
        Assert.Equal("AI-generated suggestion", NoteBuilder.StatusLabel(EvidenceStatus.AiGeneratedSuggestion));
    }
}

public class CaptureValidationTests
{
    private static CapturePayload Valid() => new()
    {
        Provider = "chatgpt", ConversationId = "abc-123", Url = "https://chatgpt.com/c/abc-123",
        Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "hi" }, new CapturedTurn { Index = 0, Role = "assistant", Text = "hello" }]
    };

    [Fact] public void Accepts_valid_payload() => Assert.Null(CaptureValidation.Validate(Valid()));
    [Fact] public void Rejects_unknown_provider() => Assert.NotNull(CaptureValidation.Validate(Valid() with { Provider = "bing" }));
    [Fact] public void Rejects_url_from_another_host() => Assert.NotNull(CaptureValidation.Validate(Valid() with { Url = "https://evil.example/c/abc" }));
    [Fact] public void Rejects_non_https() => Assert.NotNull(CaptureValidation.Validate(Valid() with { Url = "http://chatgpt.com/c/abc" }));
    [Fact] public void Rejects_path_like_conversation_ids() => Assert.NotNull(CaptureValidation.Validate(Valid() with { ConversationId = "..\\..\\windows" }));
    [Fact] public void Rejects_bad_roles() => Assert.NotNull(CaptureValidation.Validate(Valid() with { Turns = [new CapturedTurn { Role = "system", Text = "x" }] }));
    [Fact] public void Rejects_duplicate_turns_in_one_payload() =>
        Assert.NotNull(CaptureValidation.Validate(Valid() with { Turns = [new CapturedTurn { Index = 1, Role = "user", Text = "a" }, new CapturedTurn { Index = 1, Role = "user", Text = "b" }] }));
}

public class ConversationClassifierTests
{
    private static readonly HashSet<string> Projects = ["Jarvis Home", "Mindora", "Shopify"];

    [Fact]
    public void Short_or_chitchat_conversations_are_not_useful()
    {
        Assert.Equal(ArtifactKind.NotUseful, ConversationClassifier.Classify([("user", "thanks"), ("assistant", "You're welcome!")], Projects).Kind);
    }

    [Fact]
    public void Code_answers_are_technical_artifacts()
    {
        var c = ConversationClassifier.Classify([("user", "Write a PowerShell script to list large files"), ("assistant", "Here you go:\n```powershell\nGet-ChildItem -Recurse | Sort Length\n```\nThis lists files sorted by size. " + new string('x', 200))], Projects);
        Assert.Equal(ArtifactKind.TechnicalArtifact, c.Kind);
        Assert.Contains("powershell", c.Topics);
    }

    [Fact]
    public void Learning_questions_are_learning_records()
    {
        var c = ConversationClassifier.Classify([("user", "Explain how vector databases work"), ("assistant", "A vector database stores embeddings... " + new string('y', 300))], Projects);
        Assert.Equal(ArtifactKind.LearningRecord, c.Kind);
    }

    [Fact]
    public void Project_mentions_with_decisions_are_project_or_decision_records()
    {
        var c = ConversationClassifier.Classify([("user", "For Jarvis Home should we go with MQTT or HTTP? We decided earlier to keep it local."), ("assistant", "Given the trade-off, I recommend MQTT; decision: go with MQTT. " + new string('z', 300))], Projects);
        Assert.Equal(ArtifactKind.DecisionRecord, c.Kind);
        Assert.Equal("Jarvis Home", c.Project);
        Assert.Equal("Projects/Jarvis Home", ConversationClassifier.FolderFor(c.Kind, c.Project));
    }
}
