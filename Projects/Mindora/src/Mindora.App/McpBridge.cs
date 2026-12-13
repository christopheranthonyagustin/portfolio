using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Mindora.App;

/// <summary>
/// "mindora mcp": the stdio side of Mindora's MCP server. Each JSON-RPC line from the AI client is posted to the running
/// worker's loopback endpoint (/v1/mcp) and the reply is written back as one line. The bridge opens no database and reads
/// no configuration file: a client started from a packaged app (Claude Desktop) sees a virtualized, stale copy of
/// %LOCALAPPDATA%, but the loopback network is shared, so every client reaches the same server and the real data.
/// </summary>
public static class McpBridge
{
    public static string DefaultUrl()
    {
        var port = Environment.GetEnvironmentVariable("MINDORA__Receiver__Port") is { Length: > 0 } p && int.TryParse(p, out var n) ? n : 47821;
        return $"http://127.0.0.1:{port}/v1/mcp";
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var ui = Array.IndexOf(args, "--url");
        var url = ui >= 0 && ui + 1 < args.Length ? args[ui + 1] : Environment.GetEnvironmentVariable("MINDORA_MCP_URL") ?? DefaultUrl();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !(uri.IsLoopback))
        {
            Console.Error.WriteLine("mindora mcp: the URL must be a loopback address (http://127.0.0.1:<port>/v1/mcp)");
            return 64;
        }
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };
        await RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), http, uri, CancellationToken.None);
        return 0;
    }

    public static async Task RunAsync(Stream input, Stream output, HttpClient http, Uri url, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var gate = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            running.Add(Task.Run(async () =>
            {
                var reply = await ForwardAsync(http, url, line, ct);
                if (reply is null) return;
                await gate.WaitAsync(ct);
                try { await writer.WriteLineAsync(reply); }
                finally { gate.Release(); }
            }, ct));
            running.RemoveAll(t => t.IsCompleted);
        }
        await Task.WhenAll(running);
    }

    private static async Task<string?> ForwardAsync(HttpClient http, Uri url, string line, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(line, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            req.Headers.Accept.ParseAdd("application/json");
            using var r = await http.SendAsync(req, ct);
            if (r.StatusCode == HttpStatusCode.Accepted) return null;   // a notification
            var body = (await r.Content.ReadAsStringAsync(ct)).Trim();
            if (r.IsSuccessStatusCode && body.StartsWith('{')) return body.Replace("\n", " ").Replace("\r", "");
            return Error(line, $"Mindora answered HTTP {(int)r.StatusCode}");
        }
        catch (HttpRequestException)
        {
            return Error(line, "Mindora is not running: its worker starts at Windows sign-in (task \"Mindora\"); check with 'mindora status'.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Error(line, "Mindora did not answer in time.");
        }
    }

    /// <summary>A JSON-RPC error for a request; nothing for a notification or an unreadable line.</summary>
    private static string? Error(string line, string message)
    {
        JsonNode? id;
        try { id = JsonNode.Parse(line)?["id"]?.DeepClone(); } catch (System.Text.Json.JsonException) { return null; }
        if (id is null) return null;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } }.ToJsonString();
    }
}
