using Microsoft.Extensions.Logging;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;

namespace Mindora.Infrastructure.Sync;

public sealed record SyncRun(ScanSummary Scan, IndexSummary? Index, int LinkNotesUpdated, int LinkNotesProposed, int DocumentsPublished, int TempFilesRemoved, bool MoreQueued)
{
    public override string ToString() =>
        $"{Scan}; links updated={LinkNotesUpdated} proposed={LinkNotesProposed}; documents published={DocumentsPublished}; temp removed={TempFilesRemoved}" +
        (Index is not null ? $"; index: {Index}" : "") + (MoreQueued ? "; more changes queued for the next pass" : "");
}

/// <summary>
/// Keeps the vault, the registry, the lexical index (FTS), the vector index and the published knowledge in step.
/// Entry points: <see cref="ReconcileAsync"/> (full reconciliation: startup, schedule, after downtime or watcher overflow)
/// and <see cref="SyncPathsAsync"/> (incremental, from file system notifications). Both are idempotent.
/// </summary>
public sealed class PortfolioSync(
    MindoraOptions options,
    Store store,
    IngestionPipeline pipeline,
    VectorIndexer indexer,
    LinkIntegrity links,
    DocumentPublisher documents,
    ILogger<PortfolioSync> log)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<SyncRun> ReconcileAsync(CancellationToken ct, bool index = true)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureDiskSpace();
            var scan = await pipeline.ScanAsync(ct);
            var (lu, lp, dp) = AfterChanges(scan.Changes);
            dp += PublishPendingDocuments();
            var temp = CleanTemp();
            var idx = index ? await indexer.IndexPendingAsync(ct) : null;
            var more = scan.Deferred > 0 && store.Enqueue("scan", "scan:vault:continue", new { reason = "batch limit" }, TimeSpan.FromSeconds(5));
            store.SetSetting("sync.last_reconcile", DateTime.UtcNow.ToString("o"));
            var run = new SyncRun(scan, idx, lu, lp, dp, temp, scan.Deferred > 0);
            store.Audit("sync.reconciled", null, new { scan = scan.ToString(), links_updated = lu, links_proposed = lp, documents = dp, temp_removed = temp, deferred = scan.Deferred, queued = more });
            log.LogInformation("Reconciliation: {Run}", run);
            return run;
        }
        finally { _gate.Release(); }
    }

    public async Task<SyncRun> SyncPathsAsync(IReadOnlyCollection<string> paths, CancellationToken ct, bool index = true)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureDiskSpace();
            var scan = await pipeline.SyncPathsAsync(paths, ct);
            var (lu, lp, dp) = AfterChanges(scan.Changes);
            var idx = index && (scan.Created + scan.Updated + scan.Restored + scan.Missing) > 0 ? await indexer.IndexPendingAsync(ct) : null;
            store.SetSetting("sync.last_incremental", DateTime.UtcNow.ToString("o"));
            return new SyncRun(scan, idx, lu, lp, dp, 0, false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Follow-up work for what changed: link integrity after renames/moves and document knowledge notes.</summary>
    private (int LinksUpdated, int LinksProposed, int DocumentsPublished) AfterChanges(IReadOnlyList<SyncChange> changes)
    {
        int lu = 0, lp = 0, dp = 0;
        foreach (var c in changes)
        {
            try
            {
                if (c.Kind == "relocated" && c.OldPath is not null && c.NewPath is not null)
                {
                    var r = links.AfterRelocation(c.OldPath, c.NewPath);
                    lu += r.Updated;
                    lp += r.Proposed;
                }
                if (c.Kind is "created" or "updated" or "relocated" or "restored" or "promoted" && c.SourceId is { } id
                    && store.GetSource(id) is { Kind: SourceKind.Document })
                {
                    var d = documents.Publish(id);
                    if (d.Outcome is "created" or "updated") dp++;
                    RememberDocumentDecision(id, d.Outcome);
                }
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Follow-up for {Kind} {Identity} failed", c.Kind, c.Identity);
                store.Audit("sync.followup_failed", c.Identity, new { c.Kind, error = e.Message });
            }
        }
        return (lu, lp, dp);
    }

    /// <summary>
    /// Documents that have no knowledge note yet (for example the first run, or after publishing was turned on).
    /// A decision that does not produce a note (too short, covered by a note of yours) is remembered per content
    /// version, so it is not re-evaluated on every pass.
    /// </summary>
    public int PublishPendingDocuments(int? max = null)
    {
        if (!options.Publishing.PublishDocuments) return 0;
        var limit = max ?? Math.Max(1, options.Sync.MaxFilesPerPass);
        var candidates = store.Rows("""
            SELECT s.id, s.content_hash FROM sources s
            WHERE s.kind='Document' AND s.status IN ('Chunked','Indexed') AND s.linked_to_source_id IS NULL
              AND NOT EXISTS (SELECT 1 FROM artifacts a WHERE a.canonical_key = 'document:' || s.id)
              AND NOT EXISTS (SELECT 1 FROM settings x WHERE x.key = 'docpub.' || s.id AND x.value = s.content_hash)
            ORDER BY s.id LIMIT $l
            """, r => (Id: r.GetInt64(0), Hash: r.GetString(1)), ("$l", limit));
        var n = 0;
        foreach (var (id, _) in candidates)
        {
            try
            {
                var d = documents.Publish(id);
                if (d.Outcome is "created" or "updated") n++;
                RememberDocumentDecision(id, d.Outcome);
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Publishing document {Id} failed", id);
                store.Audit("document.publish_failed", id.ToString(), new { error = e.Message });
            }
        }
        return n;
    }

    private void RememberDocumentDecision(long id, string outcome)
    {
        if (outcome is "skipped" or "covered" or "linked" or "needs-review" && store.GetSource(id) is { } s) store.SetSetting("docpub." + id, s.ContentHash);
    }

    private void EnsureDiskSpace()
    {
        var free = FreeDiskMb(options.DataPath);
        if (free >= 0 && free < options.Storage.MinFreeDiskMb)
        {
            store.Audit("disk.low", options.DataPath, new { free_mb = free });
            throw new IOException($"Free disk space {free} MB below minimum {options.Storage.MinFreeDiskMb} MB; synchronization paused.");
        }
    }

    /// <summary>Removes Mindora's own temporary files older than the retention period (never anything in the vault).</summary>
    public int CleanTemp()
    {
        if (!Directory.Exists(options.TempPath)) return 0;
        var cutoff = DateTime.UtcNow.AddHours(-Math.Max(1, options.Sync.TempRetentionHours));
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(options.TempPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(f) >= cutoff) continue;
                File.Delete(f);
                n++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (n > 0) store.Audit("temp.cleaned", options.TempPath, new { files = n, older_than_hours = options.Sync.TempRetentionHours });
        return n;
    }

    public static long FreeDiskMb(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace / (1024 * 1024); }
        catch { return -1; }
    }
}
