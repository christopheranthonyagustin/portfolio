using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Sync;

namespace Mindora.App;

/// <summary>
/// Background worker started after Windows login (Task Scheduler). Recovers interrupted jobs at startup, reconciles the
/// portfolio (catching up on everything that changed while it was not running), watches the vault for changes, schedules
/// periodic reconciliation and inbox processing, runs the durable queue, and shuts down gracefully.
/// </summary>
public sealed class Worker(MindoraOptions o, Store store, JobProcessor jobs, Mindora.Infrastructure.Email.EmailRegistry email, QdrantProcess qdrant, PortfolioWatcher watcher, ILogger<Worker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = store.RecoverJobs(jobs.Owner);
        store.Audit("worker.started", jobs.Owner, new { recovered_jobs = recovered, vault = o.VaultPath });
        log.LogInformation("Mindora worker started; recovered {Recovered} interrupted job(s)", recovered);
        try { await qdrant.EnsureRunningAsync(stoppingToken); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Qdrant start failed; degraded mode"); }

        // Watch first, then reconcile: a change made during the startup reconciliation is still noticed.
        try { watcher.Start(); }
        catch (Exception e) { log.LogWarning(e, "File watcher could not start; relying on scheduled reconciliation"); }

        var nextEmailRecovery = DateTime.UtcNow;
        var nextScan = DateTime.UtcNow.AddSeconds(15);
        var nextInbox = DateTime.UtcNow.AddSeconds(30);
        var nextNightly = NextNightly(DateTime.Now, o.Knowledge.NightlyHour);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (watcher.Drain() is { } batch)
                {
                    if (batch.Overflow || batch.Paths.Count > 5000)
                    {
                        store.Enqueue("scan", "scan:vault:overflow", new { reason = batch.Overflow ? "watcher overflow" : "too many changes" });
                    }
                    else if (batch.Paths.Count > 0)
                        store.Enqueue("sync.paths", "sync:" + Guid.NewGuid().ToString("N"), new { paths = batch.Paths });
                }
                if (DateTime.UtcNow >= nextScan)
                {
                    store.Enqueue("scan", "scan:vault", new { });
                    nextScan = DateTime.UtcNow.AddSeconds(Math.Max(60, o.Ingestion.ScanIntervalSeconds));
                }
                if (DateTime.UtcNow >= nextInbox)
                {
                    if (Directory.Exists(o.InboxPath) && Directory.EnumerateFiles(o.InboxPath).Any()) store.Enqueue("inbox", "inbox", new { });
                    nextInbox = DateTime.UtcNow.AddSeconds(60);
                }
                if (DateTime.Now >= nextNightly)
                {
                    // Nightly knowledge reconcile (merge late duplicates, recompute skill stages); only once extraction is enabled.
                    if (o.Knowledge.ExtractionEnabled) store.Enqueue("knowledge.reconcile", $"knowledge:reconcile:{DateTime.Now:yyyyMMdd}", new { });
                    nextNightly = NextNightly(DateTime.Now.AddMinutes(1), o.Knowledge.NightlyHour);
                }
                if (o.Email.Enabled && DateTime.UtcNow >= nextEmailRecovery)
                {
                    // Crash/power-loss recovery: expired stage leases, and mail stored but never queued.
                    var (leases, queued) = email.Recover();
                    if (leases + queued > 0) log.LogInformation("Email recovery: {Leases} lease(s) released, {Queued} message(s) queued", leases, queued);
                    nextEmailRecovery = DateTime.UtcNow.AddMinutes(1);
                }
                await jobs.RunReadyAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Worker loop error");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { break; }
        }
        watcher.Stop();
        store.Audit("worker.stopped", jobs.Owner);
        log.LogInformation("Mindora worker stopped gracefully");
    }

    /// <summary>The next local time at the given hour, after <paramref name="from"/>.</summary>
    public static DateTime NextNightly(DateTime from, int hour)
    {
        var t = from.Date.AddHours(Math.Clamp(hour, 0, 23));
        return t > from ? t : t.AddDays(1);
    }
}
