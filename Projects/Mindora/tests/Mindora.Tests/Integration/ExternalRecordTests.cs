using System.Net;
using System.Text;
using System.Text.Json;
using Mindora.Core.Obsidian;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>POST /v1/records: normalized external records (as n8n sends them) through the one pipeline. Synthetic data.</summary>
public class ExternalRecordTests
{
    private static HttpRequestMessage Post(object body, string? token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/records") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        if (token is not null) req.Headers.Authorization = new("Bearer", token);
        return req;
    }

    private static object Mail(string content, string key, string id = "msg-1001") => new
    {
        source = "gmail", externalId = id, title = "Interview invitation from Example Logistics", content,
        timestamp = "2026-11-20T09:30:00Z", url = "https://mail.example.test/msg/1001", idempotencyKey = key,
        metadata = new { from = "recruiter@example.test", labels = new[] { "jobs" } },
        attachments = new[] { new { name = "Job description.pdf", reference = "att-77", contentType = "application/pdf" } }
    };

    [Fact]
    public async Task Ai_assistant_record_accepts_missing_optional_metadata_without_inventing_it()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var minimal = new { source = "ai-assistant", externalId = "minimal-session", content = "Synthetic voice transcript without optional fields." };
        using var response = await f.Client.SendAsync(Post(minimal, f.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("created", result.RootElement.GetProperty("outcome").GetString());
        var rel = result.RootElement.GetProperty("note").GetString()!;
        var note = File.ReadAllText(Path.Combine(f.Env.Vault, rel));
        Assert.Contains("Synthetic voice transcript without optional fields.", note, StringComparison.Ordinal);
        Assert.DoesNotContain("session_started_at", note, StringComparison.Ordinal);
        Assert.DoesNotContain("speaker_roles", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ai_assistant_extraction_preserves_roles_and_rejects_owner_claims_and_unconfirmed_decisions()
    {
        var fake = new FakeChat((system, _) =>
        {
            Assert.Contains("Meeting participants are never the owner", system.ReplaceLineEndings(" "), StringComparison.Ordinal);
            Assert.Contains("Do not extract a decision from an AI suggestion", system, StringComparison.Ordinal);
            return """
                {"facts":[
                  {"type":"skill","name":"bounded exponential backoff","claim":"The owner has this skill.","quote":"Add bounded exponential backoff.","speaker":"assistant"},
                  {"type":"decision","name":"three-attempt ceiling","claim":"A decision was made.","quote":"The team agreed on a three-attempt ceiling.","speaker":"participant"},
                  {"type":"skill","name":"three-attempt ceiling","claim":"The owner has this skill.","quote":"The team agreed on a three-attempt ceiling.","speaker":"participant"}
                ]}
                """;
        });
        await using var f = await ReceiverFixture.StartAsync(c =>
        {
            c["Mindora:Knowledge:ExtractionEnabled"] = "true";
            c["Mindora:Knowledge:ExtractDocuments"] = "true";
        }, chat: fake);
        const string sessionId = "governance-session";
        var transcript = "[2026-12-09T01:02:03Z] [user] (Me)\nI asked about reliable retries.\n\n" +
                         "[2026-12-09T01:02:10Z] [meeting-participant] (Other Speaker)\nThe team agreed on a three-attempt ceiling.\n\n" +
                         "[2026-12-09T01:02:20Z] [assistant-suggestion] (AI Assistant)\nAdd bounded exponential backoff.";
        var response = await f.Client.SendAsync(Post(new
        {
            source = "ai-assistant", externalId = sessionId, title = "Governance test session", content = transcript,
            timestamp = "2026-12-09T01:02:03Z", idempotencyKey = "governance-session-v1"
        }, f.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var source = Assert.Single(f.Env.Get<Store>().ListSources().Where(s => s.MindoraId == "external:ai-assistant:governance-session:1"));
        var extracted = await f.Env.Get<Mindora.Infrastructure.Knowledge.KnowledgeService>().ExtractSourceAsync(source.Id, default);
        Assert.Equal("ok", extracted.Outcome);
        Assert.Equal(3, extracted.Candidates);
        Assert.Equal(0, extracted.Accepted);
        Assert.Equal(3, extracted.Rejected);
        Assert.Contains(extracted.Rejections, r => r.Reason == "assistant text is not evidence about you");
        Assert.Contains(extracted.Rejections, r => r.Reason == "assistant or participant text is not a confirmed decision");
        Assert.Contains(extracted.Rejections, r => r.Reason == "participant text is not evidence about you");

        var note = File.ReadAllText(Path.Combine(f.Env.Vault, source.Path!));
        var turns = Mindora.Infrastructure.Knowledge.KnowledgeService.AiAssistantTranscriptTurns(Mindora.Core.Obsidian.ObsidianParser.Parse(note).Body, 2000);
        Assert.Equal(["user", "participant", "assistant"], turns.Select(t => t.Role));
    }

    [Fact]
    public async Task Oversized_ai_assistant_record_is_rejected_by_the_existing_receiver_limit()
    {
        await using var f = await ReceiverFixture.StartAsync(c => c["Mindora:Receiver:MaxPayloadBytes"] = "10000");
        var large = new { source = "ai-assistant", externalId = "oversized-session", content = new string('x', 20_000) };
        using var response = await f.Client.SendAsync(Post(large, f.Token));
        Assert.Equal((HttpStatusCode)413, response.StatusCode);
        Assert.Empty(f.Env.Get<Store>().ListSources());
    }

    [Fact]
    public async Task A_record_becomes_an_indexed_evidence_note_and_a_resend_or_a_change_never_overwrites_it()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var store = f.Env.Get<Store>();

        // n8n sends no Origin header; the token is still required.
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(Post(Mail("x", "k0"), null))).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await f.Client.SendAsync(Post(new { source = "gmail", externalId = "", content = "x" }, f.Token))).StatusCode);

        var first = await f.Client.SendAsync(Post(Mail("Example Logistics invites you to a warehouse systems project manager interview on 3 December.", "gmail:msg-1001:v1"), f.Token));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var r1 = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("created", r1.GetProperty("outcome").GetString());
        var note1 = r1.GetProperty("note").GetString()!;
        Assert.StartsWith("Knowledge/Evidence/External/gmail/2026-11-20 Interview invitation", note1);
        var text1 = File.ReadAllText(Path.Combine(f.Env.Vault, note1));
        var parsed = ObsidianParser.Parse(text1);
        Assert.Equal("external:gmail:msg-1001:1", parsed.MindoraId);
        Assert.Contains("original_url: \"https://mail.example.test/msg/1001\"", text1);
        Assert.Contains("Job description.pdf (application/pdf): att-77", text1);
        Assert.Contains("**from**: recruiter@example.test", text1);
        Assert.Contains("**labels**: jobs\n", text1.Replace("\r\n", "\n"));   // a list stays on one line

        // Indexed by the same pipeline as a vault note, unverified (not "AI generated").
        var src = store.ListSources().Single(s => s.MindoraId == "external:gmail:msg-1001:1");
        Assert.Equal(Mindora.Core.Model.SourceKind.VaultNote, src.Kind);
        Assert.Equal(Mindora.Core.Model.EvidenceStatus.Unverified, src.EvidenceStatus);
        await f.Env.Get<VectorIndexer>().IndexPendingAsync(default);
        var hits = await f.Env.Get<HybridRetriever>().HybridAsync("warehouse systems project manager interview", 5, default);
        Assert.Contains(hits, h => h.SourceId == src.Id);

        // The same idempotency key again: nothing happens.
        var again = JsonDocument.Parse(await (await f.Client.SendAsync(Post(Mail("Example Logistics invites you to a warehouse systems project manager interview on 3 December.", "gmail:msg-1001:v1"), f.Token))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("duplicate", again.GetProperty("outcome").GetString());
        // A new key with the same content: unchanged.
        var same = JsonDocument.Parse(await (await f.Client.SendAsync(Post(Mail("Example Logistics invites you to a warehouse systems project manager interview on 3 December.", "retry-2"), f.Token))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unchanged", same.GetProperty("outcome").GetString());

        // Changed content: a second revision that links the first; the first is kept exactly as it was.
        var changed = JsonDocument.Parse(await (await f.Client.SendAsync(Post(Mail("Correction: the interview moved to 5 December.", "gmail:msg-1001:v2"), f.Token))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("revised", 2), (changed.GetProperty("outcome").GetString(), changed.GetProperty("revision").GetInt32()));
        var note2 = changed.GetProperty("note").GetString()!;
        Assert.Contains($"previous_revision: \"[[{note1[..^3]}]]\"", File.ReadAllText(Path.Combine(f.Env.Vault, note2)));
        Assert.Equal(text1, File.ReadAllText(Path.Combine(f.Env.Vault, note1)));
        Assert.Equal(2, store.Count("SELECT COUNT(*) FROM external_records WHERE source='gmail' AND external_id='msg-1001'"));
        Assert.Equal(2, store.ListSources().Count(s => s.MindoraId?.StartsWith("external:gmail:msg-1001:") == true));
    }

    [Fact]
    public async Task Ai_assistant_session_uses_the_existing_pipeline_and_preserves_roles_provenance_and_revisions()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var store = f.Env.Get<Store>();
        const string sessionId = "test-session-7f5a";
        const string firstContent = "[2026-12-09T01:02:03Z] [user] (Me) We resolved the queue retry issue.\n\n[2026-12-09T01:02:10Z] [assistant-suggestion] (AI Assistant) Add bounded exponential backoff.";
        object Record(string content, string key) => new
        {
            source = "ai-assistant", externalId = sessionId, title = "AI Assistant interview session",
            content, timestamp = "2026-12-09T01:00:00Z", idempotencyKey = key,
            metadata = new
            {
                source_application = "AI Assistant", source_type = "ai-assisted-conversation", session_id = sessionId,
                session_started_at = "2026-12-09T01:00:00Z", session_ended_at = "2026-12-09T01:05:00Z",
                turn_count = 2, verification = "unverified", speaker_roles = new[] { "user", "assistant-suggestion" }
            }
        };

        var firstResponse = await f.Client.SendAsync(Post(Record(firstContent, "ai-assistant:test-session-7f5a:v1"), f.Token));
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        using var firstJson = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        Assert.Equal("created", firstJson.RootElement.GetProperty("outcome").GetString());
        var firstPath = firstJson.RootElement.GetProperty("note").GetString()!;
        var firstNote = File.ReadAllText(Path.Combine(f.Env.Vault, firstPath));
        Assert.Contains("[user] (Me)", firstNote, StringComparison.Ordinal);
        Assert.Contains("[assistant-suggestion] (AI Assistant)", firstNote, StringComparison.Ordinal);
        Assert.Contains("**source_application**: AI Assistant", firstNote, StringComparison.Ordinal);
        Assert.Contains("verification: \"unverified\"", firstNote, StringComparison.Ordinal);

        var source = Assert.Single(store.ListSources().Where(s => s.MindoraId == "external:ai-assistant:test-session-7f5a:1"));
        Assert.Equal(Mindora.Core.Model.EvidenceStatus.Unverified, source.EvidenceStatus);
        Assert.True(store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$id", ("$id", source.Id)) > 0);
        await f.Env.Get<VectorIndexer>().IndexPendingAsync(default);
        var hits = await f.Env.Get<HybridRetriever>().HybridAsync("queue retry issue bounded exponential backoff", 10, default);
        Assert.Contains(hits, hit => hit.SourceId == source.Id);

        using var duplicateJson = JsonDocument.Parse(await (await f.Client.SendAsync(Post(Record(firstContent, "ai-assistant:test-session-7f5a:v1"), f.Token))).Content.ReadAsStringAsync());
        Assert.Equal("duplicate", duplicateJson.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(1, store.Count("SELECT COUNT(*) FROM external_records WHERE source='ai-assistant' AND external_id=$id", ("$id", sessionId)));

        var changed = firstContent + "\n\n[2026-12-09T01:03:00Z] [meeting-participant] (Other Speaker) The retry ceiling is three attempts.";
        using var revisionJson = JsonDocument.Parse(await (await f.Client.SendAsync(Post(Record(changed, "ai-assistant:test-session-7f5a:v2"), f.Token))).Content.ReadAsStringAsync());
        Assert.Equal("revised", revisionJson.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, revisionJson.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(firstNote, File.ReadAllText(Path.Combine(f.Env.Vault, firstPath)));
        Assert.Equal(2, store.Count("SELECT COUNT(*) FROM external_records WHERE source='ai-assistant' AND external_id=$id", ("$id", sessionId)));
    }
}
