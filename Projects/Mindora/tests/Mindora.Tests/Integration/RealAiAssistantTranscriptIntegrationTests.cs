using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Retrieval;
using Xunit.Sdk;

namespace Mindora.Tests.Integration;

/// <summary>Full local transcript ingestion through POST /v1/records, real BGE-M3 and a unique disposable Qdrant collection.</summary>
public sealed class RealAiAssistantTranscriptIntegrationTests
{
    [SkippableFact]
    public async Task Transcript_flows_through_receiver_sqlite_fts_chunks_ollama_qdrant_and_hybrid_retrieval()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        var probeEmbedding = new OllamaEmbeddingProvider(http, new OllamaOptions());
        var probeVector = new QdrantVectorStore(http, new QdrantOptions(), "probe");
        Skip.IfNot(await probeEmbedding.IsAvailableAsync(default) && await probeVector.IsAvailableAsync(default), "Local Ollama bge-m3 and Qdrant are required.");

        var collection = "mindora_aiassistant_" + Guid.NewGuid().ToString("N")[..12];
        await using var f = await ReceiverFixture.StartAsync(c => c["Mindora:Qdrant:Collection"] = collection, realOllamaAndQdrant: true);
        var qdrant = f.Env.Get<QdrantVectorStore>();
        try
        {
            const string sessionId = "isolated-voice-meeting-session";
            const string content = "[2026-12-09T02:00:00Z] [user] (Me) The deployment failed because the queue retried forever.\n\n" +
                "[2026-12-09T02:00:10Z] [meeting-participant] (Other Speaker) We agreed on a three-attempt ceiling.\n\n" +
                "[2026-12-09T02:00:20Z] [assistant-suggestion] (AI Assistant) Use bounded exponential backoff and preserve a dead-letter queue.";
            var requestBody = new
            {
                source = "ai-assistant", externalId = sessionId, title = "Isolated AI Assistant transcript fixture", content,
                timestamp = "2026-12-09T02:00:00Z", idempotencyKey = "isolated-aiassistant-session-v1",
                metadata = new
                {
                    source_application = "AI Assistant", source_type = "meeting", session_id = sessionId,
                    session_started_at = "2026-12-09T02:00:00Z", session_ended_at = "2026-12-09T02:01:00Z",
                    verification = "unverified", speaker_roles = new[] { "user", "meeting-participant", "assistant-suggestion" }
                }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/records")
            {
                Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new("Bearer", f.Token);
            using var response = await f.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("created", result.RootElement.GetProperty("outcome").GetString());
            var notePath = result.RootElement.GetProperty("note").GetString()!;
            var noteText = File.ReadAllText(Path.Combine(f.Env.Vault, notePath));
            Assert.Contains(content, noteText, StringComparison.Ordinal);
            Assert.Contains("source_type", noteText, StringComparison.Ordinal);
            Assert.Contains("unverified", noteText, StringComparison.Ordinal);

            var store = f.Env.Get<Store>();
            var source = Assert.Single(store.ListSources().Where(s => s.MindoraId == "external:ai-assistant:isolated-voice-meeting-session:1"));
            Assert.Equal(Mindora.Core.Model.EvidenceStatus.Unverified, source.EvidenceStatus);
            Assert.True(store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$id", ("$id", source.Id)) > 0);
            Assert.True(store.Count("SELECT COUNT(*) FROM external_records WHERE source='ai-assistant' AND external_id=$id", ("$id", sessionId)) == 1);
            var lexical = store.LexicalSearch("queue retried forever bounded exponential backoff", 10);
            Assert.Contains(lexical, hit => hit.SourceId == source.Id);

            var indexed = await f.Env.Get<VectorIndexer>().IndexPendingAsync(default);
            Assert.True(indexed.Available, indexed.Reason);
            Assert.True(indexed.Embedded > 0);
            Assert.True(indexed.Upserted > 0);
            var chunks = store.ChunksForSource(source.Id);
            var points = await qdrant.GetPointsAsync(chunks.Select(c => c.Id).ToArray(), default);
            Assert.NotEmpty(points);
            Assert.All(points, point => { Assert.Equal(source.Id, point.SourceId); Assert.Equal(1024, point.Vector.Length); });

            var exact = await f.Env.Get<HybridRetriever>().HybridAsync("bounded exponential backoff dead-letter queue", 10, default);
            Assert.Contains(exact, hit => hit.SourceId == source.Id && hit.LexicalScore is not null);
            var semantic = await f.Env.Get<HybridRetriever>().HybridAsync("How should temporary delivery failures be retried safely?", 10, default);
            Assert.Contains(semantic, hit => hit.SourceId == source.Id && hit.DenseScore is not null);

            using var duplicateRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/records")
            {
                Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json")
            };
            duplicateRequest.Headers.Authorization = new("Bearer", f.Token);
            using var duplicateResponse = await f.Client.SendAsync(duplicateRequest);
            using var duplicate = JsonDocument.Parse(await duplicateResponse.Content.ReadAsStringAsync());
            Assert.Equal("duplicate", duplicate.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(points.Count, await qdrant.CountAsync(default));
        }
        finally
        {
            await qdrant.DropCollectionAsync(default);
        }
    }
}
