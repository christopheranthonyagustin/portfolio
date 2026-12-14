using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mindora.Core;
using Mindora.Core.Options;

namespace Mindora.Infrastructure.Indexing;

/// <summary>Local Ollama embeddings (default BGE-M3). Never pulls models: a missing model means degraded mode.</summary>
public sealed class OllamaEmbeddingProvider(HttpClient http, OllamaOptions options) : IEmbeddingProvider
{
    public string Model => options.EmbeddingModel;

    public async Task<bool> IsAvailableAsync(CancellationToken ct) => await OllamaProbe.HasModelAsync(http, options.BaseUrl, Model, ct);

    /// <summary>Model name, digest and quantization from Ollama, plus the request settings that change vectors.</summary>
    public async Task<string?> DescribeAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var json = await http.GetFromJsonAsync<JsonObject>(options.BaseUrl.TrimEnd('/') + "/api/tags", cts.Token);
            var m = json?["models"]?.AsArray().FirstOrDefault(x => x?["name"]?.GetValue<string>() is { } n && (n == Model || n == Model + ":latest"));
            if (m is null) return null;
            var digest = m["digest"]?.GetValue<string>() ?? "";
            var quant = m["details"]?["quantization_level"]?.GetValue<string>() ?? "";
            return $"{m["name"]!.GetValue<string>()}@{digest[..Math.Min(12, digest.Length)]} quant={quant} truncate=true";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var result = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(Math.Max(1, options.EmbeddingBatchSize)))
        {
            using var resp = await http.PostAsJsonAsync(options.BaseUrl.TrimEnd('/') + "/api/embed", new { model = Model, input = batch, truncate = true }, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new InvalidOperationException("Empty Ollama response.");
            var arr = json["embeddings"]?.AsArray() ?? throw new InvalidOperationException("Ollama response has no embeddings.");
            foreach (var e in arr) result.Add(e!.AsArray().Select(x => x!.GetValue<float>()).ToArray());
        }
        if (result.Count != texts.Count) throw new InvalidOperationException($"Ollama returned {result.Count} embeddings for {texts.Count} inputs.");
        return result;
    }
}

public sealed class OllamaChatModel(HttpClient http, OllamaOptions options) : IChatModel, IJsonChatModel
{
    public string Model => options.ChatModel;

    public async Task<bool> IsAvailableAsync(CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(Model) && await OllamaProbe.HasModelAsync(http, options.BaseUrl, Model, ct);

    public async Task<string> CompleteAsync(string system, string prompt, CancellationToken ct, int maxTokens = 700)
    {
        var body = new
        {
            model = Model, stream = false,
            messages = new object[] { new { role = "system", content = system }, new { role = "user", content = prompt } },
            options = new { temperature = options.ChatTemperature, seed = options.ChatSeed, num_predict = maxTokens }
        };
        using var resp = await http.PostAsJsonAsync(options.BaseUrl.TrimEnd('/') + "/api/chat", body, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonObject>(ct);
        OllamaUsage.Record(System.Diagnostics.Activity.Current, json, options.ChatTemperature, options.ChatSeed);
        return json?["message"]?["content"]?.GetValue<string>() ?? "";
    }

    public async Task<string> CompleteJsonAsync(string system, string prompt, CancellationToken ct, int maxTokens = 1500, string? model = null)
    {
        var body = new
        {
            model = string.IsNullOrWhiteSpace(model) ? Model : model, stream = false, format = "json",
            messages = new object[] { new { role = "system", content = system }, new { role = "user", content = prompt } },
            options = new { temperature = 0.0, seed = options.ChatSeed, num_predict = maxTokens, num_ctx = 8192 }
        };
        using var resp = await http.PostAsJsonAsync(options.BaseUrl.TrimEnd('/') + "/api/chat", body, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonObject>(ct);
        return json?["message"]?["content"]?.GetValue<string>() ?? "";
    }
}

internal static class OllamaUsage
{
    /// <summary>Phoenix investigation (2026-12-14): Ollama's token counts and timings on the current LLM span, when tracing is on.</summary>
    public static void Record(System.Diagnostics.Activity? a, JsonObject? json, double temperature, int seed)
    {
        if (a is null || json is null || a.GetTagItem("openinference.span.kind") as string != Mindora.Core.Observability.MindoraTelemetry.Llm) return;
        long N(string k) { try { return json[k]?.GetValue<long>() ?? 0; } catch (Exception) { return 0; } }
        var prompt = N("prompt_eval_count"); var completion = N("eval_count");
        a.SetTag("llm.token_count.prompt", prompt);
        a.SetTag("llm.token_count.completion", completion);
        a.SetTag("llm.token_count.total", prompt + completion);
        a.SetTag("llm.invocation_parameters", $"{{\"temperature\":{temperature.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"seed\":{seed}}}");
        a.SetTag("mindora.llm.load_ms", N("load_duration") / 1_000_000);
        a.SetTag("mindora.llm.prompt_eval_ms", N("prompt_eval_duration") / 1_000_000);
        a.SetTag("mindora.llm.eval_ms", N("eval_duration") / 1_000_000);
        a.SetTag("mindora.llm.total_ms", N("total_duration") / 1_000_000);
        a.SetTag("mindora.llm.done_reason", json["done_reason"]?.ToString());
    }
}

public static class OllamaProbe
{
    public static async Task<bool> HasModelAsync(HttpClient http, string baseUrl, string model, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var json = await http.GetFromJsonAsync<JsonObject>(baseUrl.TrimEnd('/') + "/api/tags", cts.Token);
            var names = json?["models"]?.AsArray().Select(m => m?["name"]?.GetValue<string>() ?? "").ToList() ?? [];
            return names.Any(n => n == model || n == model + ":latest" || n.Split(':')[0] == model);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return false;
        }
    }
}
