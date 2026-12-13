using System.Net;
using System.Text;

namespace Mindora.Tests.Integration;

/// <summary>The record the n8n normalizer produces (artifacts/ingestion2/n8n/normalize.js, run on the synthetic TEST mail) is accepted by /v1/records, and a repeat is a duplicate.</summary>
public class N8nRecordContractTests
{
    private const string Record = """
{"source":"gmail-personal","externalId":"TEST-0001","title":"TEST: project kickoff for Example Client A","content":"TEST message. Please confirm the kickoff on 2026-01-15.","timestamp":"2026-01-10T09:00:00.000Z","url":"https://mail.google.com/mail/u/0/#all/TEST-0001","idempotencyKey":"gmail-personal:TEST-0001","attachments":[],"metadata":{"kind":"email","account":"personal","threadId":"TEST-T1","messageIdHeader":"<test-0001@example.com>","from":"TEST Sender <sender@example.com>","to":"owner@example.invalid","cc":null,"labels":["INBOX"],"authenticationResults":null,"listUnsubscribe":false,"replyTo":null}}
""";

    [Fact]
    public async Task The_normalized_gmail_record_is_accepted_once_and_a_repeat_is_a_duplicate()
    {
        await using var f = await ReceiverFixture.StartAsync();
        HttpRequestMessage Req()
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/v1/records") { Content = new StringContent(Record.Trim(), Encoding.UTF8, "application/json") };
            r.Headers.Authorization = new("Bearer", f.Token);
            return r;
        }
        using var first = await f.Client.SendAsync(Req());
        var body = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, body);
        using var again = await f.Client.SendAsync(Req());
        Assert.Contains("duplicate", await again.Content.ReadAsStringAsync());
    }
}
