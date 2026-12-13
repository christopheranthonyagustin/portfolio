using System.Net;
using System.Text.Json;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>
/// POST /v1/attachments: the bytes of a file attached to a chat, sent by the extension at the drop, then linked to the
/// chat when it gets its id. End to end: receiver, vault copy, notes, PDF text, index, retrieval. Synthetic data.
/// </summary>
public class AttachmentUploadTests
{
    private static HttpRequestMessage Post(byte[] body, string? token, string sha, string? name, string? conversation)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/attachments") { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new("application/octet-stream");
        if (token is not null) req.Headers.Authorization = new("Bearer", token);
        req.Headers.Add("X-Mindora-Provider", "chatgpt");
        req.Headers.Add("X-Mindora-Sha256", sha);
        if (name is not null) req.Headers.Add("X-Mindora-Name", Uri.EscapeDataString(name));
        if (conversation is not null) req.Headers.Add("X-Mindora-Conversation", conversation);
        return req;
    }

    [Fact]
    public async Task A_file_dropped_into_a_new_chat_is_kept_then_filed_under_the_chat_and_its_text_is_retrievable()
    {
        await using var f = await ReceiverFixture.StartAsync();
        var dir = Path.Combine(f.Env.Root, "downloads");
        Directory.CreateDirectory(dir);
        var bytes = File.ReadAllBytes(AttachmentTests.OfferPdf(dir));
        var sha = Fingerprints.Sha256(bytes);
        var knowledge = f.Env.Options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/');

        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.SendAsync(Post(bytes, null, sha, "x.pdf", null))).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await f.Client.SendAsync(Post(bytes, f.Token, new string('0', 64), "x.pdf", null))).StatusCode);   // wrong hash
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.SendAsync(Post([], f.Token, new string('1', 64), null, "c1"))).StatusCode);    // nothing to link

        // The drop: the chat has no id yet. The file is kept, nothing is in the vault.
        var staged = await f.Client.SendAsync(Post(bytes, f.Token, sha, "TEST Offer letter(2).pdf", null));
        Assert.Equal("staged", JsonDocument.Parse(await staged.Content.ReadAsStringAsync()).RootElement.GetProperty("outcome").GetString());
        Assert.False(Directory.Exists(Path.Combine(f.Env.Vault, knowledge, "Evidence", "Attachments")));

        // The chat gets its id: the extension sends the link (no bytes again).
        var linked = await f.Client.SendAsync(Post([], f.Token, sha, null, "test-conv-77"));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var r = JsonDocument.Parse(await linked.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("imported", r.GetProperty("outcome").GetString());
        var file = r.GetProperty("file").GetString()!;
        Assert.EndsWith("/Evidence/Attachments/chatgpt/TEST Offer letter(2).pdf", file);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(f.Env.Vault, file)));
        Assert.Contains("conversation_id: \"test-conv-77\"", File.ReadAllText(Path.Combine(f.Env.Vault, r.GetProperty("note").GetString()!)));
        // It reads as an offer letter, so the employment note is written too.
        var offer = r.GetProperty("offer").GetString()!;
        Assert.Contains("- **Position**: Warehouse Systems Analyst", File.ReadAllText(Path.Combine(f.Env.Vault, offer)));

        // The same file attached to a second chat: one copy, listed for both chats.
        var again = await f.Client.SendAsync(Post([], f.Token, sha, null, "test-conv-78"));
        Assert.Equal(file, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("file").GetString());
        var store = f.Env.Get<Store>();
        Assert.Equal(file, store.AttachmentsFor("chatgpt", "test-conv-77").Single().File);
        Assert.Equal(file, store.AttachmentsFor("chatgpt", "test-conv-78").Single().File);

        // The PDF's own text is extracted, chunked, indexed and found by retrieval.
        var pdf = store.ListSources().Single(s => s.Path is { } p && p.EndsWith("TEST Offer letter(2).pdf"));
        Assert.True(store.Count($"SELECT COUNT(*) FROM chunks WHERE source_id={pdf.Id} AND text LIKE '%Bereavement Leave%'") > 0);
        await f.Env.Get<VectorIndexer>().IndexPendingAsync(default);
        var hits = await f.Env.Get<HybridRetriever>().HybridAsync("bereavement leave after regularization", 5, default);
        Assert.Contains(hits, h => h.SourceId == pdf.Id);
    }
}
