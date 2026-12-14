using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Sync;

namespace Mindora.App;

public sealed record HealthReport(bool Healthy, bool Degraded, Dictionary<string, object?> Checks);

public sealed class HealthService(MindoraOptions o, Store store, IEmbeddingProvider embedder, IChatModel chat, IVectorStore vectors, IImageToText ocr, ITranscriber transcriber)
{
    public async Task<HealthReport> CheckAsync(CancellationToken ct)
    {
        var checks = new Dictionary<string, object?>();
        var dbOk = store.Db.IntegrityCheck() == "ok";
        checks["database"] = dbOk ? $"ok ({o.DatabasePath})" : "integrity check FAILED";
        checks["vault"] = Directory.Exists(o.VaultPath) ? $"ok ({o.VaultPath})" : $"NOT FOUND ({o.VaultPath})";
        var embedOk = await embedder.IsAvailableAsync(ct);
        checks["embeddings"] = embedOk ? $"ok (ollama {embedder.Model})" : $"unavailable (ollama model '{embedder.Model}' not found or Ollama not running) → lexical-only retrieval";
        var chatOk = !string.IsNullOrWhiteSpace(o.Ollama.ChatModel) && await chat.IsAvailableAsync(ct);
        checks["local_llm"] = chatOk ? $"ok (ollama {chat.Model})" : "unavailable → extractive answers, heuristic planning";
        var qdrantOk = await vectors.IsAvailableAsync(ct);
        checks["vector_store"] = qdrantOk ? $"ok ({o.Qdrant.BaseUrl}, {await vectors.CountAsync(ct)} vectors)" : $"unreachable ({o.Qdrant.BaseUrl}) → lexical-only retrieval";
        checks["ocr"] = await ocr.IsAvailableAsync(ct) ? $"ok ({ocr.Name})" : "unavailable (no Windows OCR language)";
        checks["transcription"] = transcriber.IsAvailable ? $"ok ({transcriber.Name})" : "not configured → audio/video referenced only";
        var free = FreeDiskMb(o.DataPath);
        checks["disk_free_mb"] = free;
        checks["disk"] = free >= o.Storage.MinFreeDiskMb ? "ok" : $"LOW (< {o.Storage.MinFreeDiskMb} MB): ingestion paused";
        checks["jobs"] = store.JobCounts();
        checks["receiver"] = PortOpen(o.Receiver.Port) ? $"listening on 127.0.0.1:{o.Receiver.Port}" : "not running";
        checks["stats"] = store.Stats();
        var degraded = !embedOk || !qdrantOk || !chatOk || !transcriber.IsAvailable;
        return new(dbOk && Directory.Exists(o.VaultPath) && free >= o.Storage.MinFreeDiskMb, degraded, checks);
    }

    /// <summary>The live state as an evidence passage for live operational questions (remediation 2026-12-14, P7B). It names
    /// the configured models and their state, the vector store and its vector count, the receiver and the index counts.
    /// Final remediation (P4): the first live question took about 9 s because it ran the full health check: a full SQLite
    /// <c>PRAGMA integrity_check</c> over the whole database, the index counts twice and every service probe one after
    /// another. The live reading now probes the services in parallel, each bounded by <see cref="LiveProbeTimeout"/>, reads the
    /// counts once and replaces the full integrity check by a reachability read. Nothing is cached: every reading is taken
    /// from the running services at the time of the question, and a probe that does not answer in time is reported as such,
    /// never as its last known state.</summary>
    public async Task<Mindora.Core.Model.RetrievedChunk?> LiveEvidenceAsync(CancellationToken ct)
    {
        static async Task<T?> Bounded<T>(Func<CancellationToken, Task<T>> probe, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(LiveProbeTimeout);
            try { return await probe(cts.Token).WaitAsync(cts.Token); }
            catch (Exception) when (!ct.IsCancellationRequested) { return default; }
        }
        var embedTask = Bounded<bool?>(async t => await embedder.IsAvailableAsync(t), ct);
        var chatTask = string.IsNullOrWhiteSpace(o.Ollama.ChatModel) ? Task.FromResult<bool?>(false) : Bounded<bool?>(async t => await chat.IsAvailableAsync(t), ct);
        var vectorTask = Bounded<long?>(async t => await vectors.IsAvailableAsync(t) ? await vectors.CountAsync(t) : -1, ct);
        var ocrTask = Bounded<bool?>(async t => await ocr.IsAvailableAsync(t), ct);
        var receiverTask = Task.Run(() => PortOpen(o.Receiver.Port), ct);
        Dictionary<string, long>? stats = null;
        string database;
        try { stats = store.Stats(); database = $"reachable ({o.DatabasePath}); the full integrity check runs with 'mindora health', not for a live answer"; }
        catch (Exception e) { database = "NOT reachable: " + e.GetType().Name; }
        await Task.WhenAll(embedTask, chatTask, vectorTask, ocrTask, receiverTask);
        var timeout = $"no answer within {LiveProbeTimeout.TotalSeconds:0} s";
        var embed = embedTask.Result is { } e1 ? e1 ? $"ok (ollama {embedder.Model})" : $"unavailable (ollama model '{embedder.Model}' not found or Ollama not running) -> lexical-only retrieval" : timeout;
        var chatState = string.IsNullOrWhiteSpace(o.Ollama.ChatModel) ? "not configured" : chatTask.Result is { } c1 ? c1 ? $"ok (ollama {chat.Model})" : "unavailable -> extractive answers" : timeout;
        var vector = vectorTask.Result is { } v1 ? v1 >= 0 ? $"ok ({o.Qdrant.BaseUrl}, {v1} vectors)" : $"unreachable ({o.Qdrant.BaseUrl}) -> lexical-only retrieval" : timeout;
        var ocrState = ocrTask.Result is { } o1 ? o1 ? $"ok ({ocr.Name})" : "unavailable (no Windows OCR language)" : timeout;
        var degraded = embedTask.Result != true || vectorTask.Result is not >= 0 || chatTask.Result != true || !transcriber.IsAvailable;
        var free = FreeDiskMb(o.DataPath);
        var healthy = stats is not null && Directory.Exists(o.VaultPath) && free >= o.Storage.MinFreeDiskMb;
        long S(string k) => stats is not null && stats.TryGetValue(k, out var n) ? n : 0;
        var lines = new List<string>
        {
            $"Overall: {(healthy ? "healthy" : "NOT healthy")}{(degraded ? ", degraded (an optional service is unavailable)" : "")}",
            $"Embedding model (configured): {o.Ollama.EmbeddingModel} via Ollama at {o.Ollama.BaseUrl}; state: {embed}",
            $"Local chat model (configured): {(string.IsNullOrWhiteSpace(o.Ollama.ChatModel) ? "none" : o.Ollama.ChatModel)} via Ollama; state: {chatState}",
            $"Vector store (Qdrant), collection {o.Qdrant.Collection}: {vector}",
            $"SQLite database: {database}",
            $"Receiver: {(receiverTask.Result ? $"listening on 127.0.0.1:{o.Receiver.Port}" : "not running")}",
            $"OCR: {ocrState}; transcription: {(transcriber.IsAvailable ? $"ok ({transcriber.Name})" : "not configured")}",
            $"Index counts: {S("sources")} sources, {S("chunks")} chunks, {S("vectors_synced")} vectors synced",
        };
        return Mindora.Core.Retrieval.RuntimeStatus.Passage(lines, DateTimeOffset.UtcNow);
    }

    /// <summary>Upper bound for one service probe of a live reading.</summary>
    public static readonly TimeSpan LiveProbeTimeout = TimeSpan.FromSeconds(3);

    public static long FreeDiskMb(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path))!;
            return new DriveInfo(root).AvailableFreeSpace / (1024 * 1024);
        }
        catch { return -1; }
    }

    public static bool PortOpen(int port)
    {
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync("127.0.0.1", port).Wait(300) && c.Connected;
        }
        catch { return false; }
    }
}

/// <summary>
/// Temporary media workspace. Files placed in the inbox are processed; a file is deleted only after its extraction was
/// verified (status processed and indexed chunks exist) unless retention is configured. Failed files are kept.
/// Source files elsewhere are never deleted.
/// </summary>
public sealed class MediaInbox(MindoraOptions o, IngestionPipeline pipeline, Store store, ILogger<MediaInbox> log)
{
    public async Task<(int Processed, int Failed, int Kept)> ProcessAsync(CancellationToken ct)
    {
        int ok = 0, failed = 0, kept = 0;
        Directory.CreateDirectory(o.InboxPath);
        foreach (var file in Directory.GetFiles(o.InboxPath).Where(f => !f.EndsWith(".part") && !f.EndsWith(".meta.json")))
        {
            ct.ThrowIfCancellationRequested();
            var hash = Fingerprints.Sha256File(file);
            var identity = "inbox:" + hash;
            var outcome = await pipeline.IngestFileAsync(file, ct, identityOverride: identity);
            var verified = outcome.SourceId is { } id && outcome.Status is SourceStatus.Chunked or SourceStatus.Indexed && store.ChunksForSource(id).Count > 0
                           || outcome.Action is Core.Model.DedupAction.Link or Core.Model.DedupAction.Skip && outcome.Status != SourceStatus.Failed;
            if (outcome.SourceId is { } sid)
            {
                var metaFile = file + ".meta.json";
                if (File.Exists(metaFile)) store.Audit("inbox.meta", identity, JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(metaFile)));
            }
            if (verified)
            {
                ok++;
                if (!o.Media.RetainRawMedia)
                {
                    File.Delete(file);
                    if (File.Exists(file + ".meta.json")) File.Delete(file + ".meta.json");
                    store.Audit("inbox.cleaned", identity, new { reason = "extraction verified", chunks = outcome.Chunks });
                }
                else kept++;
            }
            else
            {
                failed++;
                kept++;
                store.Audit("inbox.kept", identity, new { reason = "extraction not verified: " + outcome.Message });
                log.LogWarning("Inbox file kept, extraction not verified: {Message}", outcome.Message);
            }
        }
        return (ok, failed, kept);
    }
}

/// <summary>Starts a local Qdrant as a child process when configured (user process, loopback only, data outside the vault).</summary>
public sealed class QdrantProcess(MindoraOptions o, IVectorStore vectors, ILogger<QdrantProcess> log) : IDisposable
{
    private Process? _p;

    public async Task EnsureRunningAsync(CancellationToken ct)
    {
        if (await vectors.IsAvailableAsync(ct)) return;
        if (string.IsNullOrEmpty(o.Qdrant.ExecutablePath) || !File.Exists(o.Qdrant.ExecutablePath))
        {
            log.LogWarning("Qdrant not reachable and no executable configured; running in degraded (lexical-only) mode");
            return;
        }
        Directory.CreateDirectory(o.Qdrant.StoragePath);
        var psi = new ProcessStartInfo(o.Qdrant.ExecutablePath)
        {
            WorkingDirectory = o.Qdrant.StoragePath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        var uri = new Uri(o.Qdrant.BaseUrl);
        psi.Environment["QDRANT__SERVICE__HOST"] = "127.0.0.1";
        psi.Environment["QDRANT__SERVICE__HTTP_PORT"] = uri.Port.ToString();
        psi.Environment["QDRANT__SERVICE__GRPC_PORT"] = (uri.Port + 1).ToString();
        psi.Environment["QDRANT__STORAGE__STORAGE_PATH"] = Path.Combine(o.Qdrant.StoragePath, "storage");
        psi.Environment["QDRANT__STORAGE__SNAPSHOTS_PATH"] = Path.Combine(o.Qdrant.StoragePath, "snapshots");
        psi.Environment["QDRANT__TELEMETRY_DISABLED"] = "true";
        _p = Process.Start(psi);
        if (_p is null) return;
        _p.OutputDataReceived += (_, _) => { };
        _p.ErrorDataReceived += (_, _) => { };
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
        for (var i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            if (await vectors.IsAvailableAsync(ct)) { log.LogInformation("Qdrant started (pid {Pid})", _p.Id); return; }
            await Task.Delay(500, ct);
        }
        log.LogWarning("Qdrant did not become ready in 30 s; continuing in degraded mode");
    }

    public void Dispose()
    {
        try
        {
            if (_p is { HasExited: false }) { _p.Kill(entireProcessTree: true); _p.WaitForExit(5000); }
        }
        catch { /* best effort */ }
    }
}

/// <summary>Runs durable queue jobs. Each job is idempotent; failures retry with backoff up to MaxAttempts.</summary>
public sealed class JobProcessor(MindoraOptions o, Store store, PortfolioSync sync, VectorIndexer indexer, ConversationPublisher conversations,
    CaptureService captures, MediaInbox inbox, Mindora.Infrastructure.Knowledge.KnowledgeService knowledge,
    Mindora.Infrastructure.Knowledge.RecordRenderer renderer, Mindora.Infrastructure.Email.EmailProcessor email, ILogger<JobProcessor> log)
{
    public string Owner { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public async Task<int> RunReadyAsync(CancellationToken ct, int max = 50)
    {
        var n = 0;
        while (n < max && !ct.IsCancellationRequested)
        {
            var job = store.ClaimNext(Owner, TimeSpan.FromMinutes(30));
            if (job is null) break;
            n++;
            try
            {
                await RunAsync(job, ct);
                store.CompleteJob(job.Id, Owner);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Graceful shutdown: return job to the queue without counting a failure.
                store.RecoverJobs();
                throw;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Job {Kind} failed (attempt {Attempt})", job.Kind, job.Attempts);
                store.FailJob(job.Id, Owner, e.Message, o.Ingestion.MaxAttempts);
                store.Audit("job.failed", job.DedupeKey, new { job.Kind, job.Attempts, error = e.Message });
            }
        }
        return n;
    }

    /// <summary>After new or changed sources: extract knowledge from documents too (only when extraction is turned on).</summary>
    private void QueueDocumentExtraction()
    {
        if (o.Knowledge.ExtractionEnabled && o.Knowledge.ExtractDocuments)
            store.Enqueue("knowledge.extract-sources", "knowledge:extract-sources", new { }, TimeSpan.FromSeconds(60));
    }

    private async Task RunAsync(JobRow job, CancellationToken ct)
    {
        using var payload = JsonDocument.Parse(job.PayloadJson);
        switch (job.Kind)
        {
            case "email.process":
                // Email Intelligence 1.1: stage results and retries are kept in email_messages; the job itself always completes.
                if (o.Email.Enabled) await email.ProcessAsync(payload.RootElement.GetProperty("emailId").GetInt64(), ct);
                break;
            case "scan":
                // Full reconciliation: also the recovery path after downtime and after the watcher lost notifications.
                await sync.ReconcileAsync(ct);
                QueueDocumentExtraction();
                break;
            case "sync.paths":
                var paths = payload.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToList();
                await sync.SyncPathsAsync(paths, ct);
                QueueDocumentExtraction();
                break;
            case "index":
                await indexer.IndexPendingAsync(ct);
                QueueDocumentExtraction();
                break;
            case "inbox":
                await inbox.ProcessAsync(ct);
                await indexer.IndexPendingAsync(ct);
                break;
            case "conversation.settle":
                var provider = payload.RootElement.GetProperty("provider").GetString()!;
                var convId = payload.RootElement.GetProperty("conversationId").GetString()!;
                var state = captures.ConversationState(provider, convId);
                if (state is null) return;
                var last = DateTime.Parse(state.Value.LastActivity, null, System.Globalization.DateTimeStyles.RoundtripKind);
                var settleAt = last.AddSeconds(o.Ingestion.ConversationSettleSeconds);
                if (settleAt > DateTime.UtcNow)
                {
                    // Still active: re-schedule (new key so the current job can complete).
                    store.Enqueue("conversation.settle", $"conv:{provider}:{convId}:{last:yyyyMMddHHmmssfff}", new { provider, conversationId = convId }, settleAt - DateTime.UtcNow);
                    return;
                }
                var r = conversations.Publish(provider, convId);
                store.Audit("conversation.processed", $"{provider}:{convId}", r);
                await indexer.IndexPendingAsync(ct);
                if (o.Knowledge.ExtractionEnabled)
                    store.Enqueue("knowledge.extract", $"knowledge:{provider}:{convId}", new { provider, conversationId = convId });
                break;
            case "knowledge.extract":
            {
                var kp = payload.RootElement.GetProperty("provider").GetString()!;
                var kc = payload.RootElement.GetProperty("conversationId").GetString()!;
                var kr = await knowledge.ExtractConversationAsync(kp, kc, ct);
                store.Audit("knowledge.extract.done", $"{kp}:{kc}", new { kr.Outcome, kr.Candidates, kr.Accepted, kr.Rejected, kr.Calls });
                if (kr.Outcome == "ok" && o.Knowledge.RenderRecords) store.Enqueue("knowledge.render", "knowledge:render", new { }, TimeSpan.FromSeconds(30));
                break;
            }
            case "knowledge.extract-sources":
            {
                var (done, remaining) = await knowledge.ExtractPendingSourcesAsync(o.Knowledge.DocumentsPerRun, ct);
                store.Audit("knowledge.extract-sources.done", null, new { done, remaining });
                if (done > 0 && o.Knowledge.RenderRecords) store.Enqueue("knowledge.render", "knowledge:render", new { }, TimeSpan.FromSeconds(30));
                // A backlog is worked off a few documents at a time, so other jobs are never held up for long.
                if (done > 0 && remaining > 0) store.Enqueue("knowledge.extract-sources", $"knowledge:extract-sources:{DateTime.UtcNow:yyyyMMddHHmmss}", new { }, TimeSpan.FromSeconds(10));
                break;
            }
            case "knowledge.reconcile":
                await knowledge.NightlyAsync(ct);
                if (o.Knowledge.RenderRecords) store.Enqueue("knowledge.render", "knowledge:render", new { });
                break;
            case "knowledge.render":
                store.Audit("knowledge.render.done", null, new { result = renderer.RenderAll().ToString() });
                break;
            default:
                throw new InvalidOperationException($"Unknown job kind '{job.Kind}'.");
        }
    }
}
