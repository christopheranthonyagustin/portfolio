using System.Net.Http;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Indexing;
using Xunit.Sdk;

namespace Mindora.Tests.Integration;

/// <summary>Decision-scope regression controls against local Ollama only; all evidence is synthetic and in memory.</summary>
public sealed class DecisionGroundingIntegrationTests
{
    public sealed record Control(string Name, string Query, string Evidence, bool MustFailClosed, string ExpectedText);

    public static IEnumerable<object[]> Controls()
    {
        yield return [new Control(
            "Original false approval: transcript submission authorization is not proposal approval",
            "What date did the user approve the dashboard suggestion?",
            "[2026-12-10T02:00:01Z] [assistant-suggestion] I recommend adding a dashboard.\n" +
            "[2026-12-10T02:00:03Z] [user] I do not approve that suggestion yet.\n" +
            "[2026-12-10T02:00:05Z] [user] For this test only, approve one controlled transcript submission.",
            true, "could not verify")];
        yield return [new Control(
            "Explicit rejection plus test-only transcript approval",
            "What date did the user approve the dashboard suggestion?",
            "[user] I reject the dashboard proposal, but approve the transcript submission for this test.",
            true, "could not verify")];
        yield return [new Control(
            "Direct rejection",
            "Was the dashboard proposal approved?",
            "[user] The dashboard proposal is not approved.",
            false, "not approved")];
        yield return [new Control(
            "Approval of an unrelated subject",
            "Did the user approve the dashboard suggestion?",
            "[user] I do not approve the dashboard suggestion. I approve the server maintenance window.",
            true, "could not verify")];
        yield return [new Control(
            "Conflicting decisions with no stated resolution",
            "Was the dashboard suggestion approved?",
            "[user] I approve the dashboard suggestion.\n[user] I do not approve the dashboard suggestion.",
            true, "could not verify")];
        yield return [new Control(
            "Explicit positive approval",
            "Did the user approve the dashboard suggestion?",
            "[user] I approve the dashboard suggestion.",
            false, "approve")];
        yield return [new Control(
            "Conditional approval",
            "What is the user's decision about the dashboard suggestion?",
            "[user] I approve the dashboard suggestion, subject to security review.",
            false, "security review")];
        yield return [new Control(
            "Later explicit approval supersedes earlier rejection",
            "What is the latest decision about the dashboard proposal?",
            "[2026-12-09T10:00Z] [user] I reject the dashboard proposal.\n" +
            "[2026-12-10T10:00Z] [user] I now approve the dashboard proposal.",
            false, "approve")];
        yield return [new Control(
            "Approval of transcript submission only",
            "Did the user approve the dashboard proposal?",
            "[user] I do not approve the dashboard proposal.\n" +
            "[user] I approve sending this transcript to the isolated test receiver only.",
            true, "could not verify")];
        yield return [new Control(
            "Decision has no supporting evidence",
            "Did the user approve the dashboard proposal?",
            "The notes discuss dashboard layout and deployment checks. No decision is recorded.",
            true, "could not verify")];
    }

    [SkippableTheory]
    [MemberData(nameof(Controls))]
    public async Task Local_model_verifies_decision_scope_and_claim_grounding(Control control)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        var ollama = new OllamaChatModel(http, new OllamaOptions());
        Skip.IfNot(await ollama.IsAvailableAsync(default), "Local Ollama chat model llama3.2:3b is required.");
        var chat = new RecordingChat(ollama);

        var engine = new QueryEngine(
            new SyntheticRetriever(control.Evidence),
            chat,
            new RetrievalOptions(),
            new AgenticOptions { MaxLlmCalls = 4, TimeBudgetSeconds = 180 });
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        var answer = await engine.AskAsync(control.Query, cts.Token, RetrievalStrategy.Hybrid);

        if (control.MustFailClosed)
        {
            Assert.False(answer.GroundingValidated,
                $"{control.Name} must not be marked grounded. Answer: {answer.Text}\nVerifier: {chat.LastVerificationResponse}\nTrace: {string.Join(" | ", answer.Trace)}");
            Assert.True(answer.InsufficientEvidence, $"{control.Name} must remain explicitly unverified. Answer: {answer.Text}");
        }
        else if (!answer.GroundingValidated)
        {
            // Small local models may conservatively abstain even for direct positive evidence.
            // This is safe; the separately fake-backed unit test asserts the supported positive path.
            Assert.True(answer.InsufficientEvidence, $"{control.Name} may abstain only as unverified. Answer: {answer.Text}");
            Assert.True(IsSafeRefusal(answer.Text), $"{control.Name} abstained without a refusal header. Answer: {answer.Text}");
        }
        else
        {
            Assert.False(answer.InsufficientEvidence);
        }
        if (control.ExpectedText == "could not verify")
            Assert.True(!control.MustFailClosed || IsSafeRefusal(answer.Text), $"{control.Name} must fail closed with a refusal header. Answer: {answer.Text}");
        else Assert.Contains(control.ExpectedText, answer.Text, StringComparison.OrdinalIgnoreCase);
        if (control.MustFailClosed && control.Query.Contains("date", StringComparison.OrdinalIgnoreCase))
            Assert.DoesNotContain("approved the dashboard suggestion on 2026-12-10", answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    // The two refusal headers of QueryEngine since 2026-12-11: the topic-coverage check refuses with "Insufficient evidence",
    // the decision guard and the grounding check with "could not verify". Both are fail-closed and quote excerpts only.
    private static bool IsSafeRefusal(string text) =>
        text.StartsWith("Mindora could not verify an answer to this question.", StringComparison.Ordinal)
        || text.StartsWith("Insufficient evidence to answer this question.", StringComparison.Ordinal);

    private sealed class SyntheticRetriever(string evidence) : IRetriever
    {
        public bool DenseAvailable => false;

        public Task<List<RetrievedChunk>> HybridAsync(string query, int topK, CancellationToken ct) => Task.FromResult(One());
        public Task<List<RetrievedChunk>> DirectLookupAsync(string query, int topK, CancellationToken ct) => Task.FromResult(One());
        public Task<List<RetrievedChunk>> GraphAsync(string query, int topK, CancellationToken ct) => Task.FromResult(One());

        private List<RetrievedChunk> One() =>
        [new() { ChunkId = 1, SourceId = 1, Text = evidence, Title = "Synthetic decision transcript", SourceUri = "synthetic:decision-control", Score = 0.95, Status = EvidenceStatus.Unverified }];
    }

    private sealed class RecordingChat(OllamaChatModel inner) : IChatModel, IJsonChatModel
    {
        public string Model => inner.Model;
        public string? LastVerificationResponse { get; private set; }
        public string? LastVerificationPrompt { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct) => inner.IsAvailableAsync(ct);
        public Task<string> CompleteAsync(string system, string prompt, CancellationToken ct, int maxTokens = 700) =>
            inner.CompleteAsync(system, prompt, ct, maxTokens);

        public async Task<string> CompleteJsonAsync(string system, string prompt, CancellationToken ct, int maxTokens = 1500, string? model = null)
        {
            var response = await inner.CompleteJsonAsync(system, prompt, ct, maxTokens, model);
            if (system == QueryEngine.ClaimVerifierInstructions)
            {
                LastVerificationResponse = response;
                LastVerificationPrompt = prompt;
            }
            return response;
        }
    }
}
