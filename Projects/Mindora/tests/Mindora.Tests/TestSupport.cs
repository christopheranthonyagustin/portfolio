using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mindora.App;
using Mindora.Core;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Indexing;

namespace Mindora.Tests;

/// <summary>
/// DETERMINISTIC FAKE embedding provider for repeatable unit/E2E tests (hashed bag of words + bigrams, L2-normalized).
/// Real BGE-M3 behaviour is covered by the Ollama integration tests.
/// </summary>
public sealed class FakeEmbedder(int dim = 256, bool available = true) : IEmbeddingProvider
{
    public string Model => "fake-hash-embedder";
    public int Calls { get; private set; }
    public int TextsEmbedded { get; private set; }
    /// <summary>What DescribeAsync reports (model digest/settings); null = cannot be described.</summary>
    public string? Fingerprint { get; set; }
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(available);
    public Task<string?> DescribeAsync(CancellationToken ct) => Task.FromResult(Fingerprint);

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        Calls++;
        TextsEmbedded += texts.Count;
        return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Embed).ToList());
    }

    public float[] Embed(string text)
    {
        var v = new float[dim];
        var toks = Fingerprints.Tokens(text);
        for (var i = 0; i < toks.Count; i++)
        {
            v[(int)(Fingerprints.Hash64(toks[i]) % (ulong)dim)] += 1f;
            if (i > 0) v[(int)(Fingerprints.Hash64(toks[i - 1] + " " + toks[i]) % (ulong)dim)] += 0.5f;
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < dim; i++) v[i] /= norm;
        return v;
    }
}

/// <summary>FAKE chat model for tests: scripted responses, or unavailable.</summary>
public sealed class FakeChat(Func<string, string, string>? respond = null, bool available = true) : IChatModel
{
    public string Model => "fake-chat";
    public int Calls { get; private set; }
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(available && respond is not null);

    public Task<string> CompleteAsync(string system, string prompt, CancellationToken ct, int maxTokens = 700)
    {
        Calls++;
        return Task.FromResult(respond!(system, prompt));
    }
}

/// <summary>Isolated temporary vault + data directory with a fully composed Mindora service provider.</summary>
public sealed class TestEnv : IDisposable
{
    public string Root { get; }
    public string Vault { get; }
    public string Data { get; }
    public ServiceProvider Services { get; }
    public FakeEmbedder Embedder { get; } = new();
    public InMemoryVectorStore Vectors { get; } = new();
    public MindoraOptions Options => Services.GetRequiredService<MindoraOptions>();

    public TestEnv(Action<Dictionary<string, string?>>? config = null, IChatModel? chat = null, bool realOllamaAndQdrant = false, IImageToText? ocr = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "mindora-tests", Guid.NewGuid().ToString("N"));
        Vault = Path.Combine(Root, "vault");
        Data = Path.Combine(Root, "data");
        Directory.CreateDirectory(Vault);
        Directory.CreateDirectory(Data);
        var dict = new Dictionary<string, string?>
        {
            ["Mindora:VaultPath"] = Vault,
            ["Mindora:DataPath"] = Data,
            ["Mindora:Ingestion:ConversationSettleSeconds"] = "0",
            ["Mindora:Ollama:ChatModel"] = ""
        };
        config?.Invoke(dict);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddMindora(cfg);
        if (!realOllamaAndQdrant)
        {
            services.AddSingleton<IEmbeddingProvider>(Embedder);
            services.AddSingleton<IVectorStore>(Vectors);
        }
        if (chat is not null) services.AddSingleton(chat);
        if (ocr is not null) services.AddSingleton(ocr);
        Services = services.BuildServiceProvider();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public string WriteNote(string rel, string content)
    {
        var full = Path.Combine(Vault, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        Services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
