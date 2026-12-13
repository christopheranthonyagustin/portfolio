using System.Text;
using System.Text.Json.Nodes;
using Mindora.App;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;

namespace Mindora.Tests.Integration;

/// <summary>The MCP server (stdio JSON-RPC) answers from the one index, read-only, compactly, with source references.</summary>
public class McpServerTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private async Task<McpServer> Ready()
    {
        _env.WriteNote("Certifications/README.md", "# Certifications\n\nIndex of TEST certificates.");
        _env.WriteNote("Certifications/Cloud/TEST Cloud Practitioner.md", "# TEST Cloud Practitioner\n\nIssued by Example Cloud Academy in 2024. Credential TEST-123.");
        _env.WriteNote("Certifications/Courses/TEST Agile Basics.md", "# TEST Agile Basics\n\nCourse completion certificate from Example Learning, 2023.");
        _env.WriteNote("Projects/Demo/CLAUDE.md", "# Demo\n\nWorking notes: run quick tests only.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        await _env.Get<VectorIndexer>().IndexPendingAsync(default);
        return new McpServer(_env.Get<QueryEngine>(), _env.Get<Store>(), _env.Get<MindoraOptions>());
    }

    private static async Task<JsonObject> Call(McpServer s, string method, JsonObject? p = null, int id = 1) =>
        (await s.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p }.ToJsonString(), default))!;

    private static async Task<(string Text, bool Error)> Tool(McpServer s, string name, JsonObject args)
    {
        var r = await Call(s, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        return (r["result"]!["content"]![0]!["text"]!.GetValue<string>(), r["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Initialize_and_tools_list_describe_four_read_only_tools()
    {
        var s = await Ready();
        var init = await Call(s, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject() });
        Assert.Equal("2025-03-26", init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("mindora", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        var tools = (await Call(s, "tools/list"))["result"]!["tools"]!.AsArray();
        Assert.Equal(["search", "fetch", "list_records", "get_project_context"], tools.Select(t => t!["name"]!.GetValue<string>()));
        Assert.All(tools, t => Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>()));
        Assert.Null(await s.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", default));
        Assert.Equal(-32601, (await Call(s, "no/such"))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Search_returns_cited_excerpts_and_every_call_is_audited_without_its_results()
    {
        var s = await Ready();
        var (text, error) = await Tool(s, "search", new JsonObject { ["query"] = "Which cloud certification did Example Cloud Academy issue?" });
        Assert.False(error);
        var json = JsonNode.Parse(text)!;
        var first = json["results"]!.AsArray().First(r => r!["path"]!.GetValue<string>().Contains("cloud practitioner"));
        Assert.StartsWith("chunk:", first!["id"]!.GetValue<string>());
        Assert.Contains("Example Cloud Academy", first["text"]!.GetValue<string>());
        var audit = _env.Get<Store>().RecentAudit(5, "mcp.call");
        Assert.Contains(audit, a => a.Subject == "search" && a.Detail.Contains("Example Cloud Academy issue") && !a.Detail.Contains("TEST-123"));
    }

    [Fact]
    public async Task List_records_enumerates_the_files_of_a_folder_and_fetch_reads_one()
    {
        var s = await Ready();
        var list = JsonNode.Parse((await Tool(s, "list_records", new JsonObject { ["folder"] = "Certifications" })).Text)!;
        Assert.Equal(3, list["total"]!.GetValue<int>());
        var paths = list["records"]!.AsArray().Select(r => r!["path"]!.GetValue<string>()).ToList();
        Assert.Contains("Certifications/Courses/TEST Agile Basics.md", paths);
        var rec = list["records"]!.AsArray().First(r => r!["path"]!.GetValue<string>().EndsWith("Cloud Practitioner.md"))!;
        Assert.Contains("Example Cloud Academy", rec["starts"]!.GetValue<string>());

        var doc = JsonNode.Parse((await Tool(s, "fetch", new JsonObject { ["id"] = "Certifications/Cloud/TEST Cloud Practitioner.md" })).Text)!;
        Assert.Contains("TEST-123", doc["text"]!.GetValue<string>());
        var small = JsonNode.Parse((await Tool(s, "fetch", new JsonObject { ["id"] = doc["id"]!.GetValue<string>(), ["max_chars"] = 20 })).Text)!;
        Assert.True(small["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Paths_outside_the_vault_are_refused_and_the_project_checkpoint_is_returned()
    {
        var s = await Ready();
        var (outside, error) = await Tool(s, "list_records", new JsonObject { ["folder"] = "../.." });
        Assert.True(error);
        Assert.Contains("inside the vault", outside);
        var ctx = JsonNode.Parse((await Tool(s, "get_project_context", new JsonObject { ["project"] = "Demo" })).Text)!;
        Assert.Contains("run quick tests only", ctx["files"]![0]!["text"]!.GetValue<string>());
        Assert.True((await Tool(s, "get_project_context", new JsonObject { ["project"] = "..\\..\\Windows" })).Error);
    }

    [Fact]
    public async Task The_project_checkpoint_returns_only_the_checkpoint_section_and_an_outline_within_budget()
    {
        var s = await Ready();
        var old = string.Concat(Enumerable.Repeat("Long history of an earlier change. ", 300));
        _env.WriteNote("Projects/Demo/PROJECT_STATE.md", $"# Demo state\n\n## Checkpoint 2026-12-13\nStatus: TEST tunnel live. Next: phase 5.\n\n## Old change A\n{old}\n\n## Old change B\n{old}");
        var ctx = JsonNode.Parse((await Tool(s, "get_project_context", new JsonObject { ["project"] = "Demo" })).Text)!;
        var state = ctx["files"]![0]!;
        Assert.Contains("Next: phase 5.", state["text"]!.GetValue<string>());
        Assert.DoesNotContain("Long history", state["text"]!.GetValue<string>());
        Assert.Equal(["Old change A", "Old change B"], state["other_sections"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Contains("run quick tests only", ctx["files"]![1]!["text"]!.GetValue<string>());

        var one = JsonNode.Parse((await Tool(s, "get_project_context", new JsonObject { ["project"] = "Demo", ["section"] = "change b", ["max_chars"] = 1000 })).Text)!;
        Assert.Single(one["files"]!.AsArray());
        Assert.StartsWith("## Old change B", one["files"]![0]!["text"]!.GetValue<string>());
        Assert.True(one["files"]![0]!["text"]!.GetValue<string>().Length <= 1002);
    }

    [Fact]
    public async Task The_worker_endpoint_needs_no_token_but_refuses_browsers_and_foreign_hosts_and_the_bridge_relays_lines()
    {
        await using var f = await ReceiverFixture.StartAsync();
        f.Env.WriteNote("Certifications/TEST Badge.md", "# TEST Badge\n\nDigital badge from Example Org.");
        await f.Env.Get<IngestionPipeline>().ScanAsync(default);

        HttpRequestMessage Req(string body, string? origin = null, string? host = null)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/v1/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (origin is not null) r.Headers.Add("Origin", origin);
            if (host is not null) r.Headers.Host = host;
            return r;
        }
        const string list = """{"jsonrpc":"2.0","id":7,"method":"tools/list"}""";
        var ok = await f.Client.SendAsync(Req(list));
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("list_records", await ok.Content.ReadAsStringAsync());
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await f.Client.SendAsync(Req(list, origin: "https://evil.example"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await f.Client.SendAsync(Req(list, origin: "chrome-extension://abcdefghijklmnop"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await f.Client.SendAsync(Req(list, host: "evil.example:47821"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, (await f.Client.SendAsync(Req("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""))).StatusCode);

        var input = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""" + "\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_records","arguments":{"folder":"Certifications"}}}""" + "\n"));
        var output = new MemoryStream();
        await McpBridge.RunAsync(input, output, f.Client, new Uri(f.Client.BaseAddress!, "/v1/mcp"), default);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var call = lines.Select(l => JsonNode.Parse(l)!).Single(n => n["id"]!.GetValue<int>() == 2);
        Assert.Contains("TEST Badge.md", call["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_bridge_reports_a_stopped_worker_as_a_json_rpc_error()
    {
        using var http = new HttpClient();
        var input = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""" + "\n"));
        var output = new MemoryStream();
        await McpBridge.RunAsync(input, output, http, new Uri("http://127.0.0.1:1/v1/mcp"), default);
        var reply = JsonNode.Parse(Encoding.UTF8.GetString(output.ToArray()))!;
        Assert.Equal(3, reply["id"]!.GetValue<int>());
        Assert.Contains("not running", reply["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_stdio_loop_answers_one_json_line_per_request()
    {
        var s = await Ready();
        var input = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""" + "\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n"));
        var output = new MemoryStream();
        await s.RunAsync(input, output, default);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal([1, 2], lines.Select(l => JsonNode.Parse(l)!["id"]!.GetValue<int>()).Order());
    }
}
