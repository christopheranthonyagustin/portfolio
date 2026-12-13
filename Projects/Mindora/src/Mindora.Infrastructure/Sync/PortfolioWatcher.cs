using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Sync;

/// <summary>Changes collected by the watcher since the last drain. Overflow means notifications were lost: reconcile.</summary>
public sealed record WatchBatch(IReadOnlyList<string> Paths, bool Overflow);

/// <summary>
/// File system watcher over the vault and the document roots. Notifications are only hints: they are collected,
/// debounced and handed to <see cref="PortfolioSync.SyncPathsAsync"/>; anything lost (buffer overflow, watcher error,
/// downtime) is caught by the scheduled reconciliation, which is always the source of truth.
/// </summary>
public sealed class PortfolioWatcher(MindoraOptions options, Store store, IngestionPipeline pipeline, VaultScanner scanner, VaultPaths vault, ILogger<PortfolioWatcher> log) : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private long _lastEventTicks;
    private volatile bool _overflow;
    private readonly string _dataPath = Path.GetFullPath(options.DataPath).TrimEnd('\\') + "\\";

    public bool Running => _watchers.Count > 0;

    public void Start()
    {
        if (Running || !options.Sync.WatchEnabled) return;
        foreach (var root in new[] { vault.Root }.Concat(options.Ingestion.DocumentRoots).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                w.Created += (_, e) => Raise(e.FullPath);
                w.Changed += (_, e) => { if (!Directory.Exists(e.FullPath)) Raise(e.FullPath); };
                w.Deleted += (_, e) => Raise(e.FullPath);
                w.Renamed += (_, e) => { Raise(e.OldFullPath); Raise(e.FullPath); };
                w.Error += (_, e) => OnError(e.GetException());
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception e) when (e is ArgumentException or IOException or PlatformNotSupportedException)
            {
                log.LogWarning(e, "Cannot watch {Root}; scheduled reconciliation still covers it", root);
            }
        }
        store.SetSetting("watcher.state", Running ? $"running since {DateTime.UtcNow:o} ({_watchers.Count} root(s))" : "not running");
        store.Audit("watcher.started", vault.Root, new { roots = _watchers.Select(w => w.Path).ToList() });
    }

    /// <summary>Records a changed path (also used by tests). Irrelevant paths are ignored.</summary>
    public void Raise(string fullPath)
    {
        if (!IsRelevant(fullPath)) return;
        _pending[Path.GetFullPath(fullPath)] = 0;
        Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>The watcher lost notifications (internal buffer overflow) or failed: the next drain asks for a reconciliation.</summary>
    public void SimulateOverflow() => OnError(new InternalBufferOverflowException("simulated"));

    private void OnError(Exception? e)
    {
        _overflow = true;
        Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);
        store.SetSetting("watcher.last_overflow", DateTime.UtcNow.ToString("o"));
        store.Audit("watcher.overflow", vault.Root, new { error = e?.Message });
        log.LogWarning(e, "File watcher lost notifications; a full reconciliation is queued");
    }

    /// <summary>Returns and clears collected changes once no notification arrived for the debounce period (or immediately with force).</summary>
    public WatchBatch? Drain(bool force = false)
    {
        if (_pending.IsEmpty && !_overflow) return null;
        var quietFor = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastEventTicks), DateTimeKind.Utc);
        if (!force && quietFor < TimeSpan.FromMilliseconds(Math.Max(0, options.Sync.DebounceMilliseconds))) return null;
        var overflow = _overflow;
        _overflow = false;
        var paths = new List<string>();
        foreach (var k in _pending.Keys) if (_pending.TryRemove(k, out _)) paths.Add(k);
        return new WatchBatch(paths, overflow);
    }

    private bool IsRelevant(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var p = Path.GetFullPath(fullPath);
        if (p.StartsWith(_dataPath, StringComparison.OrdinalIgnoreCase)) return false;
        var name = Path.GetFileName(p);
        if (name.EndsWith(".mindora-tmp", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~$") || name.StartsWith(".~")) return false;
        string? rel = null;
        if (vault.IsInside(p)) rel = vault.ToRelative(p);
        else
            foreach (var r in options.Ingestion.DocumentRoots)
            {
                var root = Path.GetFullPath(r).TrimEnd('\\') + "\\";
                if (p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { rel = Path.GetRelativePath(root, p); break; }
            }
        if (rel is null) return false;
        if (scanner.IsExcluded(rel) || scanner.IsExcluded(rel + "/x")) return false;
        if (File.Exists(p)) return pipeline.IsEligible(p);
        // A folder, or a path that is gone (file or folder): keep it when it could matter.
        var ext = Path.GetExtension(p);
        return Directory.Exists(p) || ext.Length == 0 || pipeline.VaultExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public void Stop()
    {
        foreach (var w in _watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
        _watchers.Clear();
        store.SetSetting("watcher.state", $"stopped at {DateTime.UtcNow:o}");
    }

    public void Dispose()
    {
        if (!Running) return;
        try { Stop(); } catch { /* shutting down */ }
    }
}
