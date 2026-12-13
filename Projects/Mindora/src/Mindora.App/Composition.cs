using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mindora.Core;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Extraction;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Operations;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Retrieval;
using Mindora.Infrastructure.Sync;
using Mindora.Infrastructure.Vault;

namespace Mindora.App;

public static class Composition
{
    /// <summary>Configuration layering: built-in defaults → appsettings.json (next to exe) → %LOCALAPPDATA%\Mindora\config.json → MINDORA__ env vars.</summary>
    public static void AddMindoraConfiguration(this IConfigurationBuilder config, string? userConfigPath = null)
    {
        var dataDefault = new MindoraOptions().DataPath;
        var dataPath = Environment.GetEnvironmentVariable("MINDORA__DATAPATH") ?? dataDefault;
        config.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true, reloadOnChange: false);
        config.AddJsonFile(userConfigPath ?? Path.Combine(dataPath, "config.json"), optional: true, reloadOnChange: false);
        // MINDORA__Receiver__Port=47899 → Mindora:Receiver:Port (env var names are case-insensitive on Windows).
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(e => (Key: (string)e.Key, Value: e.Value as string))
            .Where(e => e.Key.StartsWith("MINDORA__", StringComparison.OrdinalIgnoreCase) && e.Value is not null)
            .ToDictionary(e => MindoraOptions.Section + ":" + e.Key["MINDORA__".Length..].Replace("__", ":"), e => e.Value, StringComparer.OrdinalIgnoreCase);
        config.AddInMemoryCollection(env);
    }

    public static IServiceCollection AddMindora(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindoraOptions>().Bind(configuration.GetSection(MindoraOptions.Section)).Configure(o =>
        {
            var tools = Path.Combine(o.DataPath, "tools");
            if (string.IsNullOrEmpty(o.Media.FfmpegPath)) o.Media.FfmpegPath = FirstExisting(Path.Combine(tools, "ffmpeg", "ffmpeg.exe"));
            if (string.IsNullOrEmpty(o.Media.WhisperPath)) o.Media.WhisperPath = FirstExisting(Path.Combine(tools, "whisper", "whisper-cli.exe"));
            if (string.IsNullOrEmpty(o.Media.WhisperModelPath)) o.Media.WhisperModelPath = FirstExisting(Path.Combine(tools, "whisper", "ggml-base.en.bin"), Path.Combine(tools, "whisper", "ggml-base.bin"));
            if (string.IsNullOrEmpty(o.Qdrant.StoragePath)) o.Qdrant.StoragePath = Path.Combine(o.DataPath, "qdrant");
        });
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MindoraOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<MindoraOptions>().Retrieval);
        services.AddSingleton(sp => sp.GetRequiredService<MindoraOptions>().Agentic);
        services.AddSingleton(sp => sp.GetRequiredService<MindoraOptions>().Media);

        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<MindoraOptions>();
            foreach (var d in new[] { o.DataPath, o.LogsPath, o.TempPath, o.BackupsPath, o.InboxPath }) Directory.CreateDirectory(d);
            var db = new Db(o.DatabasePath);
            db.Migrate();
            return db;
        });
        services.AddSingleton<Store>();
        services.AddSingleton<VaultPaths>();
        services.AddSingleton<VaultScanner>();
        services.AddSingleton(sp => new SecretStore(sp.GetRequiredService<MindoraOptions>().SecretsPath));

        services.AddHttpClient("ollama", (sp, c) => c.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<MindoraOptions>().Ollama.TimeoutSeconds));
        services.AddHttpClient("qdrant", c => c.Timeout = TimeSpan.FromSeconds(60));
        services.AddSingleton<IEmbeddingProvider>(sp => new OllamaEmbeddingProvider(sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"), sp.GetRequiredService<MindoraOptions>().Ollama));
        services.AddSingleton<IChatModel>(sp => new OllamaChatModel(sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"), sp.GetRequiredService<MindoraOptions>().Ollama));
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<MindoraOptions>();
            return new QdrantVectorStore(sp.GetRequiredService<IHttpClientFactory>().CreateClient("qdrant"), o.Qdrant, o.Ollama.EmbeddingModel);
        });
        services.AddSingleton<IVectorStore>(sp => sp.GetRequiredService<QdrantVectorStore>());

        services.AddSingleton<IImageToText>(sp => new WindowsOcrImageToText(sp.GetRequiredService<MediaOptions>()));
        services.AddSingleton<ITranscriber>(sp => new WhisperCppTranscriber(sp.GetRequiredService<MediaOptions>(), sp.GetRequiredService<MindoraOptions>().TempPath));
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<MindoraOptions>();
            var ocr = sp.GetRequiredService<IImageToText>();
            var tr = sp.GetRequiredService<ITranscriber>();
            return new ExtractorRegistry(
            [
                new MarkdownExtractor(), new PlainTextExtractor(), new PdfExtractor(ocr, o.TempPath), new DocxExtractor(), new XlsxExtractor(), new PptxExtractor(), new HtmlExtractor(),
                new ImageExtractor(ocr), new AudioExtractor(tr), new VideoExtractor(tr, ocr, o.Media, o.TempPath)
            ]);
        });
        services.AddSingleton<IngestionPipeline>();
        services.AddSingleton<VectorIndexer>();
        services.AddSingleton<HybridRetriever>();
        services.AddSingleton<IRetriever>(sp => sp.GetRequiredService<HybridRetriever>());
        services.AddSingleton<NoteLinks>();
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<MindoraOptions>();
            var store = sp.GetRequiredService<Store>();
            var chat = string.IsNullOrWhiteSpace(o.Ollama.ChatModel) ? null : sp.GetRequiredService<IChatModel>();
            var hybrid = sp.GetRequiredService<HybridRetriever>();
            var links = sp.GetRequiredService<NoteLinks>();
            // Live operational questions read the health check directly (remediation 2026-12-14, P7B).
            return new QueryEngine(sp.GetRequiredService<IRetriever>(), chat, o.Retrieval, o.Agentic, store.TitleOrAliasMentioned, hybrid.ParentOf, links.For)
            { LiveStatus = ct => sp.GetRequiredService<HealthService>().LiveEvidenceAsync(ct) };
        });
        services.AddSingleton(sp => new PublishingPolicy(sp.GetRequiredService<MindoraOptions>().Publishing));
        services.AddSingleton<VaultWriter>();
        services.AddSingleton<NoteRefiner>();
        services.AddSingleton<CaptureService>();
        services.AddSingleton<GeneratedNotes>();
        services.AddSingleton<KnowledgeCleanup>();
        services.AddSingleton<ProjectRecords>();
        services.AddSingleton<Mindora.Infrastructure.Quality.VaultAudit>();
        services.AddSingleton<Mindora.Infrastructure.Quality.CoverageReport>();
        services.AddSingleton<TranscriptPublisher>();
        services.AddSingleton<ConversationRepair>();
        services.AddSingleton<ConversationRebuild>();
        services.AddSingleton<Mindora.Infrastructure.Knowledge.KnowledgeExtractor>();
        services.AddSingleton<Mindora.Infrastructure.Knowledge.KnowledgeReconciler>();
        services.AddSingleton<Mindora.Infrastructure.Knowledge.KnowledgeService>();
        services.AddSingleton<Mindora.Infrastructure.Knowledge.RecordRenderer>();
        services.AddSingleton<Mindora.Infrastructure.Ingestion.ExternalRecords>();
        services.AddSingleton<Mindora.Infrastructure.Ingestion.Attachments>();
        services.AddSingleton<Mindora.Infrastructure.Ingestion.AttachmentInbox>();
        services.AddSingleton<ConversationPublisher>();
        services.AddSingleton<DocumentPublisher>();
        services.AddSingleton<LinkIntegrity>();
        services.AddSingleton<PortfolioSync>();
        services.AddSingleton<PortfolioWatcher>();
        services.AddSingleton<SyncReport>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<MediaInbox>();
        services.AddSingleton<HealthService>();
        services.AddSingleton<RetrievalTools>();
        services.AddSingleton<QdrantProcess>();
        services.AddSingleton<Mindora.Infrastructure.Email.EmailRegistry>();
        services.AddSingleton(sp => new Mindora.Infrastructure.Email.EmailProcessor(sp.GetRequiredService<MindoraOptions>(), sp.GetRequiredService<Mindora.Infrastructure.Email.EmailRegistry>(),
            sp.GetRequiredService<Mindora.Infrastructure.Ingestion.ExternalRecords>(), string.IsNullOrWhiteSpace(sp.GetRequiredService<MindoraOptions>().Ollama.ChatModel) ? null : sp.GetRequiredService<IChatModel>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Mindora.Infrastructure.Email.EmailProcessor>>()));
        services.AddSingleton<JobProcessor>();
        return services;
    }

    private static string FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists) ?? paths[0];
}
