using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mindora.Core.Dedup;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Extraction;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Ingestion;

/// <summary>What happened to one source during synchronization.</summary>
public sealed record SyncChange(string Kind, long? SourceId, string Identity, string? OldIdentity = null, string? OldPath = null, string? NewPath = null);

public sealed record IngestOutcome(string Identity, DedupAction Action, SourceStatus Status, long? SourceId, string Message, int Chunks = 0)
{
    /// <summary>Lifecycle event, when the file was more than unchanged: created, updated, relocated, restored, linked.</summary>
    public string? Event { get; init; }
    public string? OldIdentity { get; init; }
    public string? OldPath { get; init; }
}

public sealed record ScanSummary(int Discovered, int Created, int Updated, int Unchanged, int Linked, int Failed, int Unsupported, int Missing, TimeSpan Elapsed)
{
    public int Relocated { get; init; }
    public int Restored { get; init; }
    public int Deleted { get; init; }
    /// <summary>Changed files left for the next pass (batch limit).</summary>
    public int Deferred { get; init; }
    /// <summary>Indexed files that now match an exclusion rule (for example third-party library docs). Taken out of search; the files are untouched.</summary>
    public int Excluded { get; init; }
    public IReadOnlyList<SyncChange> Changes { get; init; } = [];

    public override string ToString() =>
        $"discovered={Discovered} created={Created} updated={Updated} unchanged={Unchanged} linked={Linked} relocated={Relocated} restored={Restored} " +
        $"failed={Failed} unsupported={Unsupported} missing={Missing} excluded={Excluded} deleted={Deleted} deferred={Deferred} elapsed={Elapsed.TotalSeconds:F1}s";
}

/// <summary>
/// Offline ingestion: Discover → Register → Deduplicate → Extract → Normalize → Structure/Chunk → Evaluate →
/// (Embed/Index by <see cref="Indexing.VectorIndexer"/>) → Reconcile → Audit. Idempotent: unchanged inputs do no work.
/// Continuous synchronization: renames/moves keep the source's identity (id, chunks, vectors, history), deletions are
/// soft with a retention period, restored files are recognized, and only changed chunks are re-indexed.
/// </summary>
public sealed class IngestionPipeline(
    MindoraOptions options,
    Store store,
    ExtractorRegistry extractors,
    VaultScanner scanner,
    VaultPaths vault,
    ILogger<IngestionPipeline> log)
{
    private readonly DedupEngine _dedup = new(options.Dedup.NearDuplicateThreshold);
    private readonly IChunkingStrategy _chunker = ChunkingStrategies.Create(options.Ingestion.Chunking);

    /// <summary>Extensions monitored inside the vault: notes plus configured document types that have a loader.</summary>
    public IReadOnlyCollection<string> VaultExtensions =>
        options.Vault.NoteExtensions.Concat(options.Vault.DocumentExtensions.Where(e => extractors.SupportedExtensions.Contains(e, StringComparer.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>All eligible files under the vault and the configured document roots.</summary>
    public IEnumerable<DiscoveredFile> DiscoverAll(CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in scanner.Discover(vault.Root, VaultExtensions, ct))
            if (seen.Add(f.FullPath)) yield return f;
        foreach (var root in options.Ingestion.DocumentRoots.Where(Directory.Exists))
            foreach (var f in scanner.Discover(root, extractors.SupportedExtensions, ct))
                if (seen.Add(f.FullPath)) yield return f;
    }

    /// <summary>True when a path is a file Mindora should track (eligible extension, inside a monitored root, not excluded).</summary>
    public bool IsEligible(string fullPath)
    {
        fullPath = Path.GetFullPath(fullPath);
        var ext = Path.GetExtension(fullPath);
        if (vault.IsInside(fullPath))
            return VaultExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) && !scanner.IsExcluded(vault.ToRelative(fullPath));
        foreach (var root in options.Ingestion.DocumentRoots)
        {
            var r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            if (fullPath.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                return extractors.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) && !scanner.IsExcluded(Path.GetRelativePath(r, fullPath));
        }
        return false;
    }

    private bool UnderMonitoredRoot(string path) =>
        vault.IsInside(path) || options.Ingestion.DocumentRoots.Any(r => path.StartsWith(Path.GetFullPath(r).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Full reconciliation of the monitored roots against the registry (also used after downtime and watcher overflow).</summary>
    /// <summary>
    /// Rebuilds the index from the files themselves: every file found in the vault (and the document folders) is processed
    /// again, forced, known sources first in id order so the earliest copy of a duplicate stays canonical. A file the
    /// database never saw is registered like on a first scan. Nothing in the vault is changed. Embeddings come from the
    /// cache when the text is unchanged. Returns (reprocessed known sources, new sources).
    /// </summary>
    public async Task<(int Known, int New)> ReprocessAllFilesAsync(CancellationToken ct)
    {
        var files = DiscoverAll(ct).Select(f => (f.FullPath, Existing: store.GetSourceByIdentity(IdentityFor(f.FullPath)))).ToList();
        int known = 0, added = 0;
        foreach (var (path, existing) in files.OrderBy(x => x.Existing?.Id ?? long.MaxValue).ThenBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            await IngestFileAsync(path, ct, identityOverride: existing?.Identity, force: existing is not null);
            if (existing is null) added++; else known++;
        }
        store.Audit("reindex.from_vault", vault.Root, new { known, added });
        return (known, added);
    }

    public async Task<ScanSummary> ScanAsync(CancellationToken ct, bool includeDocumentRoots = true)
    {
        var sw = Stopwatch.StartNew();
        var outcomes = new List<IngestOutcome>();
        var changes = new List<SyncChange>();
        var discovered = DiscoverAll(ct).Where(f => includeDocumentRoots || vault.IsInside(f.FullPath)).ToList();
        var seen = new HashSet<string>(discovered.Select(f => IdentityFor(f.FullPath)));
        var work = 0;
        var deferred = 0;

        foreach (var f in discovered)
        {
            ct.ThrowIfCancellationRequested();
            if (work >= Math.Max(1, options.Sync.MaxFilesPerPass) && !LooksUnchanged(f))
            {
                deferred++;
                continue;
            }
            var o = await IngestFileAsync(f.FullPath, ct);
            outcomes.Add(o);
            if (o.Event is not null)
            {
                work++;
                changes.Add(new SyncChange(o.Event, o.SourceId, o.Identity, o.OldIdentity, o.OldPath, f.FullPath));
            }
        }
        store.MarkSeen(seen);

        // Files that disappeared: soft-delete (Missing), invalidate their index entries, evaluate dependent knowledge.
        var missing = 0;
        var excluded = 0;
        foreach (var s in store.ListSources().Where(s => s.Path is not null && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted) && s.Kind != SourceKind.ConversationTurn))
            {
                // Still on disk but now excluded (for example third-party library docs): leave the file alone, take it out of search.
                if (!seen.Contains(s.Identity) && File.Exists(s.Path) && vault.IsInside(s.Path!) && scanner.IsExcluded(vault.ToRelative(s.Path!)))
                {
                    var ev = options.Vault.IndexEvaluationArtifacts ? null : EvaluationArtifacts.Classify(vault.ToRelative(s.Path!));
                    if (ExcludeFromIndex(s, ev is { } e ? EvaluationArtifacts.Reason(e) : ExcludedReason)) excluded++;
                    continue;
                }
                if (seen.Contains(s.Identity) || File.Exists(s.Path)) continue;
                if (!UnderMonitoredRoot(s.Path!)) continue;
                if (!includeDocumentRoots && !vault.IsInside(s.Path!)) continue;
                changes.AddRange(await MarkMissingAsync(s, "File no longer present at scan time.", ct));
                missing++;
            }

        var deleted = ApplyRetention(changes);
        store.ResolveLinks();
        var summary = new ScanSummary(
            outcomes.Count,
            outcomes.Count(o => o.Event == "created" && o.Status is not (SourceStatus.Failed or SourceStatus.Unsupported)),
            outcomes.Count(o => o.Event == "updated"),
            outcomes.Count(o => o.Event is null && o.Status is not (SourceStatus.Failed or SourceStatus.Unsupported)),
            outcomes.Count(o => o.Event == "linked"),
            outcomes.Count(o => o.Status == SourceStatus.Failed),
            outcomes.Count(o => o.Status == SourceStatus.Unsupported),
            missing, sw.Elapsed)
        {
            Relocated = outcomes.Count(o => o.Event == "relocated"),
            Restored = outcomes.Count(o => o.Event == "restored"),
            Deleted = deleted,
            Deferred = deferred,
            Excluded = excluded,
            Changes = changes
        };
        store.Audit("scan.completed", vault.Root, new
        {
            summary.Discovered, summary.Created, summary.Updated, summary.Unchanged, summary.Linked, summary.Relocated, summary.Restored,
            summary.Failed, summary.Unsupported, summary.Missing, summary.Excluded, summary.Deleted, summary.Deferred, elapsed_s = summary.Elapsed.TotalSeconds
        });
        log.LogInformation("Scan completed: {Summary}", summary);
        return summary;
    }

    /// <summary>
    /// Incremental synchronization of specific paths reported by the file system watcher. New/changed files are
    /// ingested (renames and moves are recognized by content), folders are expanded, vanished paths are soft-deleted.
    /// </summary>
    public async Task<ScanSummary> SyncPathsAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var files = new List<string>();
        var vanished = new List<string>();
        foreach (var raw in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(raw)) { if (IsEligible(raw)) files.Add(raw); }
            else if (Directory.Exists(raw))
            {
                if (vault.IsInside(raw) && scanner.IsExcluded(vault.ToRelative(raw) + "/x")) continue;
                var exts = vault.IsInside(raw) ? VaultExtensions : extractors.SupportedExtensions;
                files.AddRange(scanner.Discover(raw, exts, ct).Select(f => f.FullPath).Where(IsEligible));
                // A renamed folder appears as "new folder"; the old folder path is reported separately as gone.
            }
            else vanished.Add(raw);
        }

        var outcomes = new List<IngestOutcome>();
        var changes = new List<SyncChange>();
        // New and changed files first, so a move is recognized before its old path is treated as deleted.
        foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var o = await IngestFileAsync(f, ct);
            outcomes.Add(o);
            if (o.Event is not null) changes.Add(new SyncChange(o.Event, o.SourceId, o.Identity, o.OldIdentity, o.OldPath, f));
        }
        store.MarkSeen(files.Select(IdentityFor));

        var missing = 0;
        if (vanished.Count > 0)
            foreach (var s in store.ListSources().Where(s => s.Path is not null && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted) && s.Kind != SourceKind.ConversationTurn))
            {
                var hit = vanished.Any(v => s.Path!.Equals(v, StringComparison.OrdinalIgnoreCase) || s.Path!.StartsWith(v.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
                if (!hit || File.Exists(s.Path)) continue;
                changes.AddRange(await MarkMissingAsync(s, "Removed (file system notification).", ct));
                missing++;
            }

        store.ResolveLinks();
        var summary = new ScanSummary(outcomes.Count, outcomes.Count(o => o.Event == "created"), outcomes.Count(o => o.Event == "updated"),
            outcomes.Count(o => o.Event is null), outcomes.Count(o => o.Event == "linked"), outcomes.Count(o => o.Status == SourceStatus.Failed),
            outcomes.Count(o => o.Status == SourceStatus.Unsupported), missing, sw.Elapsed)
        {
            Relocated = outcomes.Count(o => o.Event == "relocated"),
            Restored = outcomes.Count(o => o.Event == "restored"),
            Changes = changes
        };
        store.Audit("sync.paths", null, new { paths = files.Count + vanished.Count, summary.Created, summary.Updated, summary.Relocated, summary.Restored, summary.Missing });
        return summary;
    }

    private bool LooksUnchanged(DiscoveredFile f)
    {
        var s = store.GetSourceByIdentity(IdentityFor(f.FullPath));
        return s is not null && s.SizeBytes == f.Size && s.ModifiedAt == f.ModifiedUtc.ToString("o") && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted or SourceStatus.Failed);
    }

    public string IdentityFor(string fullPath) =>
        VaultPaths.Identity(vault.IsInside(fullPath) ? vault.ToRelative(fullPath) : Path.GetFullPath(fullPath));

    public const string ExcludedReason = "Excluded from indexing by a vault exclusion rule (for example third-party library docs, Vault.ExcludeThirdPartyDocs). The file itself is unchanged.";

    /// <summary>
    /// An indexed file that now matches an exclusion rule. Its chunks leave search, its status becomes Skipped with the
    /// reason, and history stays. The file is never touched. Returns false when it was already excluded.
    /// </summary>
    private bool ExcludeFromIndex(SourceRow s, string reason)
    {
        if (s.Status == SourceStatus.Skipped && s.Error == reason) return false;
        store.DeleteChunks(s.Id);
        store.SetSourceStatus(s.Id, SourceStatus.Skipped, reason);
        store.Audit("source.excluded", s.Identity, new { s.Id, path = s.Path, reason, was = s.Status.ToString() });
        return true;
    }

    /// <summary>
    /// Release 1.6.1: apply the evaluation-artifact policy to sources already indexed (by path rule, or by the marker in the
    /// file's first lines). Their chunks leave the lexical and vector indexes; the file, source row, versions and history
    /// stay, with the reason on the row and in the audit log. Dry run unless apply. Nothing happens when the environment
    /// indexes evaluation artifacts on purpose.
    /// </summary>
    public List<(string Identity, string Reason)> ExcludeEvaluationArtifacts(bool apply)
    {
        var hits = new List<(string, string)>();
        if (options.Vault.IndexEvaluationArtifacts) return hits;
        foreach (var s in store.ListSources().Where(s => s.Path is not null && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted) && s.Kind != SourceKind.ConversationTurn))
        {
            if (!vault.IsInside(s.Path!)) continue;
            string? reason = EvaluationArtifacts.Classify(vault.ToRelative(s.Path!)) is { } c ? EvaluationArtifacts.Reason(c) : null;
            if (reason is null && Path.GetExtension(s.Path!).ToLowerInvariant() is ".md" or ".txt" && File.Exists(s.Path))
            {
                try
                {
                    using var r = new StreamReader(s.Path!);
                    var head = new char[2000];
                    var n = r.ReadBlock(head, 0, head.Length);
                    if (EvaluationArtifacts.HasMarker(new string(head, 0, n))) reason = EvaluationArtifacts.Reason(MarkerRule);
                }
                catch (IOException) { }
            }
            if (reason is null || (s.Status == SourceStatus.Skipped && s.Error == reason)) continue;
            hits.Add((s.Identity, reason));
            if (apply) ExcludeFromIndex(s, reason);
        }
        return hits;
    }

    private static readonly (string, string) MarkerRule = ("marked", "the file carries the " + EvaluationArtifacts.Marker + " marker");

    /// <summary>
    /// A source disappeared. Its chunks leave the lexical and vector indexes (vectors via tombstones), the registry row,
    /// versions and history stay, and every knowledge record that depends on it is re-evaluated. Nothing in the vault is deleted.
    /// </summary>
    public async Task<IReadOnlyList<SyncChange>> MarkMissingAsync(SourceRow s, string reason, CancellationToken ct)
    {
        var changes = new List<SyncChange> { new("missing", s.Id, s.Identity, OldPath: s.Path) };
        store.DeleteChunks(s.Id);
        store.SetSourceStatus(s.Id, SourceStatus.Missing, reason);
        store.Audit("source.missing", s.Identity, new { s.Id, path = s.Path, reason, retention_days = options.Sync.MissingRetentionDays });

        EvaluateDependents(s.Identity, lost: true);

        // A Mindora-generated note the user deleted: remember it so it is not silently recreated.
        if (s.MindoraId is { } mid && store.GetArtifactByKey(mid) is { } art && art.Status is "current" or "outdated")
        {
            var stillThere = store.SourceByMindoraId(mid) is { } other && other.Id != s.Id && other.Path is not null && File.Exists(other.Path);
            if (!stillThere)
            {
                store.SetArtifactStatus(art.Id, "note-deleted", "The note was deleted outside Mindora; it is not recreated automatically.");
                store.Flag(mid, "note-deleted", $"Generated note '{art.NotePath}' was deleted. Mindora keeps the knowledge record and does not recreate the note. Restore the file (or its revision) to resume updates.");
            }
        }

        // A duplicate that was linked to the vanished file becomes the canonical copy (its own content is indexed).
        foreach (var dup in store.SourcesLinkedTo(s.Id))
        {
            store.Unlink(dup.Id);
            if (dup.Path is not null && File.Exists(dup.Path))
            {
                var o = await IngestFileAsync(dup.Path, ct, force: true);
                changes.Add(new SyncChange("promoted", o.SourceId, o.Identity, OldIdentity: s.Identity, NewPath: dup.Path));
            }
        }
        return changes;
    }

    /// <summary>Re-evaluates knowledge records that cite a source that was lost (or came back).</summary>
    public void EvaluateDependents(string identity, bool lost)
    {
        foreach (var art in store.ArtifactsDependingOn(identity))
        {
            if (!lost)
            {
                if (art.Status is "source-missing" or "source-deleted")
                {
                    store.SetArtifactStatus(art.Id, "current", null);
                    store.ResolveFlags(art.CanonicalKey);
                    store.Audit("knowledge.source_recovered", art.CanonicalKey, new { identity });
                }
                continue;
            }
            var others = store.ArtifactSourceRefs(art.Id).Where(r => r != identity && SourceRefAlive(r)).ToList();
            if (others.Count == 0)
            {
                store.SetArtifactStatus(art.Id, "source-missing", $"Its only supporting source '{identity}' is missing.");
                store.Flag(art.CanonicalKey, "lost-only-source", $"'{art.NotePath}' lost its only supporting source ({identity}). The note is kept; review whether it is still valid.");
                store.Audit("knowledge.lost_only_source", art.CanonicalKey, new { identity, note = art.NotePath });
            }
            else store.Audit("knowledge.source_lost_still_supported", art.CanonicalKey, new { identity, remaining = others });
        }
    }

    private bool SourceRefAlive(string sourceRef)
    {
        if (sourceRef.StartsWith("conversation:", StringComparison.Ordinal)) return true; // raw captures are kept in Mindora
        var s = store.GetSourceByIdentity(sourceRef);
        return s is not null && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted);
    }

    /// <summary>Missing sources older than the retention period become Deleted (optionally purging stored content).</summary>
    public int ApplyRetention(List<SyncChange>? changes = null, DateTime? now = null)
    {
        var cutoff = (now ?? DateTime.UtcNow).AddDays(-Math.Max(0, options.Sync.MissingRetentionDays));
        var n = 0;
        foreach (var s in store.ListSources(status: SourceStatus.Missing))
        {
            var since = store.MissingSince(s.Id);
            if (since is null || DateTime.Parse(since, null, System.Globalization.DateTimeStyles.RoundtripKind) > cutoff) continue;
            store.SetSourceStatus(s.Id, SourceStatus.Deleted, $"Missing for more than {options.Sync.MissingRetentionDays} day(s).");
            if (options.Sync.PurgeDeletedContent) store.PurgeContent(s.Id);
            foreach (var art in store.ArtifactsDependingOn(s.Identity).Where(a => a.Status == "source-missing"))
            {
                store.SetArtifactStatus(art.Id, "source-deleted", $"Its only supporting source '{s.Identity}' was deleted (retention period over).");
                store.Flag(art.CanonicalKey, "source-deleted", $"'{art.NotePath}' is no longer supported by any source. The note and its history are kept.");
            }
            store.Audit("source.deleted", s.Identity, new { s.Id, missing_since = since, purged = options.Sync.PurgeDeletedContent });
            changes?.Add(new SyncChange("deleted", s.Id, s.Identity, OldPath: s.Path));
            n++;
        }
        return n;
    }

    /// <summary>
    /// Recognizes a new path as an existing source that was renamed, moved or restored elsewhere (same content).
    /// The source keeps its id, chunks, vectors, versions and history; only its path and identity change.
    /// </summary>
    private SourceRow? TryRelocate(string fullPath, FileInfo fi, string identity, out string? oldIdentity, out string? oldPath)
    {
        oldIdentity = null;
        oldPath = null;
        var hash = Fingerprints.Sha256File(fullPath);
        var candidates = store.RelocationCandidates(hash, fi.Length);
        if (candidates.Count == 0) return null;
        var name = Path.GetFileName(fullPath);
        var parent = Path.GetFileName(Path.GetDirectoryName(fullPath));
        var pick = candidates.FirstOrDefault(c => Path.GetFileName(c.Path!).Equals(name, StringComparison.OrdinalIgnoreCase))
                   ?? candidates.FirstOrDefault(c => string.Equals(Path.GetFileName(Path.GetDirectoryName(c.Path!)), parent, StringComparison.OrdinalIgnoreCase))
                   ?? candidates.First();
        oldIdentity = pick.Identity;
        oldPath = pick.Path;
        var reason = Path.GetDirectoryName(pick.Path!)!.Equals(Path.GetDirectoryName(fullPath), StringComparison.OrdinalIgnoreCase) ? "renamed"
            : Path.GetFileName(pick.Path!).Equals(name, StringComparison.OrdinalIgnoreCase) ? "moved" : "moved and renamed";
        if (pick.Status is SourceStatus.Missing or SourceStatus.Deleted) reason += " (restored at a new location)";
        store.Relocate(pick.Id, identity, fullPath, reason);
        AfterRelocate(pick, fullPath);
        return store.GetSource(pick.Id);
    }

    /// <summary>True for a transcript note whose conversation has no captured turns in the database.</summary>
    private bool CaptureMissing(string mindoraId)
    {
        if (!mindoraId.StartsWith("conversation:transcript:", StringComparison.Ordinal)) return false;
        var parts = mindoraId.Split(':', 4);
        if (parts.Length < 4) return false;
        using var c = store.Db.Open();
        return Db.Scalar<long>(c, "SELECT COUNT(*) FROM captures WHERE provider=$p AND conversation_id=$c", ("$p", parts[2]), ("$c", parts[3])) == 0;
    }

    private SourceRow? TryRelocateByMindoraId(string mindoraId, string fullPath, string identity, out string? oldIdentity, out string? oldPath)
    {
        oldIdentity = null;
        oldPath = null;
        var pick = store.VanishedByMindoraId(mindoraId).FirstOrDefault();
        if (pick is null) return null;
        oldIdentity = pick.Identity;
        oldPath = pick.Path;
        store.Relocate(pick.Id, identity, fullPath, "generated note moved (identified by mindora_id)");
        AfterRelocate(pick, fullPath);
        return store.GetSource(pick.Id);
    }

    private void AfterRelocate(SourceRow before, string newPath)
    {
        // A title derived from the old file name follows the rename.
        var oldStem = Path.GetFileNameWithoutExtension(before.Path!);
        if (before.Title == oldStem) store.Retitle(before.Id, Path.GetFileNameWithoutExtension(newPath));
        // Knowledge records pointing at a generated note follow the note.
        if (before.MindoraId is { } mid && store.GetArtifactByKey(mid) is { } art && vault.IsInside(newPath))
        {
            store.SetArtifactPath(art.Id, vault.ToRelative(newPath));
            if (art.Status == "note-deleted") store.SetArtifactStatus(art.Id, "current", null);
            store.ResolveFlags(mid, "note-deleted");
        }
    }

    /// <summary>
    /// A source marked Disputed only because another certificate from the same template "conflicted" with it (before the
    /// same-subject check existed) is not disputed: back to Unverified. One recorded conflict with a source about the same
    /// subject (a real other version) keeps it Disputed.
    /// </summary>
    /// <summary>A conflict between a file's new version and its own previous version (not with another document).</summary>
    public static bool IsVersionConflict(string layer, long? related, long sourceId) => layer == "version-conflict" || related == sourceId;

    private void ClearCrossSubjectDisputes(long sourceId, string identity, string title, string text)
    {
        var all = store.DedupDecisions(sourceId, 500).Where(d => d.Action == nameof(DedupAction.Conflict)).ToList();
        var conflicts = all.Where(d => !IsVersionConflict(d.Layer, d.Related, sourceId)).ToList();
        if (all.Count == 0) return;
        if (conflicts.Count == 0)
        {
            store.SetEvidenceStatus(sourceId, EvidenceStatus.Unverified);
            store.Audit("dedup.conflict_cleared", identity, new { reason = "Every recorded conflict is between versions of this same file: the current version supersedes the earlier one (release 1.6.1). Both versions stay in history.", was = "Disputed" });
            return;
        }
        foreach (var d in conflicts)
        {
            if (d.Related is not { } rel || rel == sourceId || store.GetSource(rel) is not { } other) return;
            if (Subjects.Same(title, text, other.Title, store.GetRawText(rel) ?? "")) return;
        }
        store.SetEvidenceStatus(sourceId, EvidenceStatus.Unverified);
        store.Audit("dedup.conflict_cleared", identity, new { reason = "Every recorded conflict is with a document about a different subject (for example another certificate from the same template)." });
    }

    /// <summary>
    /// Release 1.6.1 repair: sources marked Disputed only because a new version of the same file changed its own figures.
    /// Each is set back to Unverified (never Verified) with an audit entry naming the previous status and the reason.
    /// A source with any conflict against another document stays Disputed. Returns the identities changed (or that
    /// would change, when apply is false).
    /// </summary>
    public List<string> RepairVersionDisputes(bool apply)
    {
        var changed = new List<string>();
        foreach (var s in store.ListSources().Where(s => s.EvidenceStatus == EvidenceStatus.Disputed && s.Status is not (SourceStatus.Missing or SourceStatus.Deleted)))
        {
            var conflicts = store.DedupDecisions(s.Id, 500).Where(d => d.Action == nameof(DedupAction.Conflict)).ToList();
            if (conflicts.Count == 0 || !conflicts.All(d => IsVersionConflict(d.Layer, d.Related, s.Id))) continue;
            changed.Add(s.Identity);
            if (!apply) continue;
            store.SetEvidenceStatus(s.Id, EvidenceStatus.Unverified);
            store.Audit("dedup.conflict_cleared", s.Identity, new { reason = "Disputed only by changes between versions of this same file; the current version supersedes the earlier one (release 1.6.1 repair). Both versions stay in history.", was = "Disputed", version_conflicts = conflicts.Count });
        }
        return changed;
    }

    /// <summary>Ingests one file. Never modifies or deletes the file.</summary>
    public async Task<IngestOutcome> IngestFileAsync(string fullPath, CancellationToken ct, SourceKind? kindOverride = null, string? identityOverride = null, bool force = false)
    {
        fullPath = Path.GetFullPath(fullPath);
        var identity = identityOverride ?? IdentityFor(fullPath);
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists) return new(identity, DedupAction.Skip, SourceStatus.Missing, null, "File not found.");
            var modified = fi.LastWriteTimeUtc.ToString("o");
            var existing = store.GetSourceByIdentity(identity);
            string? evt = null, oldIdentity = null, oldPath = null;

            // Evaluation-artifact policy (release 1.6.1): also for files ingested directly (chat attachments, n8n records,
            // the watcher), not only through the vault scan.
            if (!options.Vault.IndexEvaluationArtifacts && vault.IsInside(fullPath) && EvaluationArtifacts.Classify(vault.ToRelative(fullPath)) is { } evc)
            {
                var why = EvaluationArtifacts.Reason(evc);
                if (existing is not null)
                {
                    ExcludeFromIndex(existing, why);
                    return new(identity, DedupAction.Skip, SourceStatus.Skipped, existing.Id, why);
                }
                store.Audit("source.excluded", identity, new { path = fullPath, reason = why });
                var noteExt = options.Vault.NoteExtensions.Contains(Path.GetExtension(fullPath), StringComparer.OrdinalIgnoreCase);
                return Register(null, identity, fullPath, fi, modified, kindOverride ?? (noteExt ? SourceKind.VaultNote : SourceKind.Document), SourceStatus.Skipped, why, Fingerprints.Sha256File(fullPath));
            }

            // Rename / move / restore elsewhere: same content under a new path keeps the existing source.
            if (existing is null && identityOverride is null && !force)
            {
                var moved = TryRelocate(fullPath, fi, identity, out oldIdentity, out oldPath);
                if (moved is not null)
                {
                    evt = "relocated";
                    if (moved.Status is not (SourceStatus.Missing or SourceStatus.Deleted or SourceStatus.Failed or SourceStatus.Registered or SourceStatus.Extracted))
                    {
                        store.TouchSource(moved.Id, moved.ContentHash, modified, fi.Length);
                        store.Audit("ingest.relocated", identity, new { from = oldIdentity });
                        return new(identity, DedupAction.Skip, moved.Status, moved.Id, $"Renamed or moved from '{oldPath}'; content unchanged, not reprocessed.")
                            { Event = evt, OldIdentity = oldIdentity, OldPath = oldPath };
                    }
                    existing = moved; // it was missing: its chunks are gone, so process it again below
                }
            }

            // A file that comes back after being missing (or deleted) is the same source: restore it.
            if (existing is not null && existing.Status is SourceStatus.Missing or SourceStatus.Deleted)
            {
                force = true;
                evt ??= "restored";
                store.Audit("source.restored", identity, new { existing.Id, was = existing.Status.ToString() });
            }
            // A file that was excluded (its chunks removed) and is eligible again, because the rule was switched off: reprocess it.
            if (existing is not null && existing.Status == SourceStatus.Skipped && (existing.Error == ExcludedReason || (options.Vault.IndexEvaluationArtifacts && EvaluationArtifacts.IsEvaluationReason(existing.Error)))) force = true;

            // Cheap change detection: same size + mtime and already processed → no hashing, no work.
            if (!force && existing is not null && existing.SizeBytes == fi.Length && existing.ModifiedAt == modified
                && existing.Status is SourceStatus.Chunked or SourceStatus.Indexed or SourceStatus.Published or SourceStatus.Skipped or SourceStatus.Unsupported)
                return new(identity, DedupAction.Skip, existing.Status, existing.Id, "Unchanged (size and timestamp).");

            var isNote = options.Vault.NoteExtensions.Contains(Path.GetExtension(fullPath), StringComparer.OrdinalIgnoreCase);
            if (isNote && fi.Length > options.Vault.MaxNoteBytes)
                return Register(existing, identity, fullPath, fi, modified, SourceKind.VaultNote, SourceStatus.Unsupported, $"Note larger than {options.Vault.MaxNoteBytes} bytes; not ingested.", "");
            if (!isNote && fi.Length > options.Vault.MaxDocumentBytes)
                return Register(existing, identity, fullPath, fi, modified, kindOverride ?? SourceKind.Document, SourceStatus.Unsupported, $"Document larger than {options.Vault.MaxDocumentBytes} bytes; not ingested.", "");

            var hash = Fingerprints.Sha256File(fullPath);
            if (!force && existing is not null && existing.ContentHash == hash && existing.Status is not (SourceStatus.Failed or SourceStatus.Registered or SourceStatus.Extracted or SourceStatus.Missing or SourceStatus.Deleted))
            {
                store.TouchSource(existing.Id, hash, modified, fi.Length);
                return new(identity, DedupAction.Skip, existing.Status, existing.Id, "Unchanged (content hash).") { Event = evt, OldIdentity = oldIdentity, OldPath = oldPath };
            }

            var extractor = extractors.For(fullPath);
            if (extractor is null)
                return Register(existing, identity, fullPath, fi, modified, kindOverride ?? SourceKind.Document, SourceStatus.Unsupported, $"No loader for '{Path.GetExtension(fullPath)}'.", hash);

            var result = await extractor.ExtractAsync(fullPath, ct);
            var kind = kindOverride ?? extractor.Kind;
            if (!result.Success)
            {
                var failed = Register(existing, identity, fullPath, fi, modified, kind, SourceStatus.Failed, result.Error ?? "Extraction failed.", hash, result.MediaStatus);
                store.Audit("extract.failed", identity, new { extractor = result.Extractor, error = result.Error, media_status = result.MediaStatus.ToString() });
                return failed;
            }

            // Normalize
            var rawText = kind == SourceKind.VaultNote ? await ExtractionText.ReadTextAsync(fullPath, ct) : result.FullText;
            if (!options.Vault.IndexEvaluationArtifacts && EvaluationArtifacts.HasMarker(rawText))
            {
                var why = EvaluationArtifacts.Reason(MarkerRule);
                if (existing is not null) store.DeleteChunks(existing.Id);
                store.Audit("source.excluded", identity, new { path = fullPath, reason = why });
                return Register(existing, identity, fullPath, fi, modified, kind, SourceStatus.Skipped, why, hash);
            }
            ObsidianNote? note = null;
            if (kind == SourceKind.VaultNote)
            {
                note = ObsidianParser.Parse(rawText, Path.GetFileNameWithoutExtension(fullPath));
                // An external record (n8n) is the owner's evidence written down by Mindora, not Mindora's own output: it stays a
                // vault note and unverified. Everything else with a mindora_id is generated.
                if (note.MindoraId is { } gen && !gen.StartsWith("external:", StringComparison.Ordinal)) kind = SourceKind.GeneratedNote;
                // Home and the dashboards (phase 3) are lists of links to record notes: nothing in them is not already indexed.
                // A transcript is indexed from its raw capture, unless the capture is not in the database (the database was
                // rebuilt from the vault): then the transcript note is the only copy and is indexed itself.
                if (note.MindoraId is { } mid && ((mid.StartsWith("conversation:") && !CaptureMissing(mid)) || mid.StartsWith("proposal-") || mid.StartsWith("document:") || mid.StartsWith("dashboard:")))
                {
                    // A generated note that the user moved (and possibly edited) is still the same note.
                    if (existing is null && identityOverride is null)
                    {
                        var moved = TryRelocateByMindoraId(mid, fullPath, identity, out oldIdentity, out oldPath);
                        if (moved is not null) { existing = moved; evt = "relocated"; }
                    }
                    // Its content is already indexed from the raw capture/document (with source provenance): avoid redundant knowledge.
                    var o = Register(existing, identity, fullPath, fi, modified, SourceKind.GeneratedNote, SourceStatus.Skipped, "Generated from content Mindora already indexed at its source.", hash, mindoraId: mid);
                    if (existing is null && o.SourceId is { } sid)
                        store.AddDedupDecision(sid, identity, new DedupDecision(DedupAction.Link, "Mindora-generated note derived from an already-indexed source (" + mid + "); not re-indexed.", null, null, "generated"));
                    // Its links, tags and aliases are still part of the vault graph (backlinks, link integrity, broken-link checks).
                    if (o.SourceId is { } gid)
                        store.ReplaceGraph(gid, note.Links.Select(l => (l.IsEmbed ? "embed" : "wikilink", l.Target, l.Heading))
                            .Concat(note.MarkdownLinks.Select(u => (u.StartsWith("http") ? "url" : "mdlink", u, (string?)null))), note.Tags, note.Aliases);
                    if (evt == "restored" && store.GetArtifactByKey(mid) is { Status: "note-deleted" } art)
                    {
                        store.SetArtifactStatus(art.Id, "current", null);
                        store.ResolveFlags(mid, "note-deleted");
                    }
                    return o with { Action = DedupAction.Link, Status = SourceStatus.Skipped, Event = evt ?? (existing is null ? "linked" : "updated"), OldIdentity = oldIdentity, OldPath = oldPath };
                }
            }
            var knowledgeText = note?.Body ?? result.FullText;
            var title = result.Metadata.GetValueOrDefault("title") is { Length: > 0 } t ? t : note?.Title ?? Path.GetFileNameWithoutExtension(fullPath);
            var fingerprint = Fingerprints.ContentFingerprint(knowledgeText);

            // Deduplicate (all layers)
            // A file that failed before and extracts now (for example a scanned PDF, once page OCR exists) has the same identity
            // and hash, but its earlier row holds no knowledge: decide as if it were new, so an identical copy elsewhere is linked.
            var retry = !force && existing is not null && existing.Status is SourceStatus.Failed or SourceStatus.Registered or SourceStatus.Extracted;
            var index = store.DedupIndex();
            var decision = _dedup.Decide(new DedupCandidate(identity, hash, fingerprint, knowledgeText, title), retry ? new WithoutIdentity(index) : index);
            // Forced re-processing (reindex, restore) meets its own identity first, so the exact-duplicate layer never ran and
            // every copy of a file was indexed again on its own (re-read of 2026-12-07: 47 copies in 16 groups). A copy of an
            // earlier source with the same content is linked to it again; the earliest copy stays the canonical one.
            if (force && existing is not null && decision.Primary.Action is not DedupAction.Link && !store.SourcesLinkedTo(existing.Id).Any()
                && index.FindByContentHash(hash).Concat(index.FindByFingerprint(fingerprint))
                    .FirstOrDefault(s => s.Id < existing.Id && s.Identity != identity && store.GetSource(s.Id)?.Status is not (SourceStatus.Skipped or SourceStatus.Unsupported)) is { } canonical)
                decision = decision with { Primary = new(DedupAction.Link, $"Exact duplicate of '{canonical.Identity}' (same content); linked, not re-processed.", canonical.Id, 1.0, "content-hash") };
            if (force && decision.Primary.Action == DedupAction.Skip)
                decision = decision with { Primary = new(DedupAction.Create, "Forced re-processing (restored, canonical copy promoted or reindex requested).", null, null, "forced") };
            var meta = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["extractor"] = result.Extractor, ["metadata"] = result.Metadata, ["urls"] = result.Urls.Take(200).ToList(),
                ["tags"] = note?.Tags, ["aliases"] = note?.Aliases, ["frontmatter_valid"] = note?.FrontmatterValid
            });
            long sourceId;
            var simHash = Fingerprints.SimHash(knowledgeText);
            var evidence = kind == SourceKind.GeneratedNote ? EvidenceStatus.AiGeneratedSuggestion : EvidenceStatus.Unverified;

            switch (decision.Primary.Action)
            {
                case DedupAction.Skip:
                    // Formatting-only change of the same source: record new hash, keep chunks/vectors.
                    sourceId = existing!.Id;
                    store.TouchSource(sourceId, hash, modified, fi.Length);
                    store.AddDedupDecision(sourceId, identity, decision.Primary);
                    return new(identity, DedupAction.Skip, existing.Status, sourceId, decision.Primary.Reason) { Event = evt, OldIdentity = oldIdentity, OldPath = oldPath };

                case DedupAction.Link:
                    sourceId = existing?.Id ?? store.InsertSource(NewRow(identity, fullPath, fi, modified, kind, title, hash, fingerprint, simHash, SourceStatus.Registered, evidence, meta, note?.MindoraId));
                    if (existing is not null) store.UpdateSourceContent(sourceId, hash, fingerprint, simHash, fi.Length, modified, title, existing.Version, SourceStatus.Registered, note?.MindoraId, meta);
                    store.SetFileCreated(sourceId, fi.CreationTimeUtc);
                    store.SaveRawText(sourceId, rawText, result.Extractor);
                    store.DeleteChunks(sourceId);
                    store.LinkSource(sourceId, decision.Primary.RelatedSourceId!.Value);
                    store.AddDedupDecision(sourceId, identity, decision.Primary);
                    store.Audit("dedup.link", identity, decision.Primary);
                    return new(identity, DedupAction.Link, SourceStatus.Skipped, sourceId, decision.Primary.Reason) { Event = evt ?? "linked", OldIdentity = oldIdentity, OldPath = oldPath };

                case DedupAction.Update:
                    sourceId = existing!.Id;
                    var prevRaw = store.GetRawText(sourceId);
                    if (prevRaw is not null) store.AddVersion(sourceId, existing.Version, existing.ContentHash, existing.Fingerprint, prevRaw);
                    store.UpdateSourceContent(sourceId, hash, fingerprint, simHash, fi.Length, modified, title, existing.Version + 1, SourceStatus.Extracted, note?.MindoraId, meta);
                    evt ??= "updated";
                    break;

                default: // Create
                    if (existing is not null)
                    {
                        // Previously failed/unsupported/missing source now succeeds: same identity, new content.
                        sourceId = existing.Id;
                        if (existing.ContentHash != hash && store.GetRawText(sourceId) is { } prev)
                            store.AddVersion(sourceId, existing.Version, existing.ContentHash, existing.Fingerprint, prev);
                        store.UpdateSourceContent(sourceId, hash, fingerprint, simHash, fi.Length, modified, title, existing.ContentHash != hash && existing.ContentHash.Length > 0 ? existing.Version + 1 : existing.Version, SourceStatus.Extracted, note?.MindoraId, meta);
                        evt ??= existing.Status is SourceStatus.Failed or SourceStatus.Unsupported or SourceStatus.Registered ? "created" : "updated";
                    }
                    else
                    {
                        sourceId = store.InsertSource(NewRow(identity, fullPath, fi, modified, kind, title, hash, fingerprint, simHash, SourceStatus.Extracted, evidence, meta, note?.MindoraId));
                        evt ??= "created";
                    }
                    break;
            }
            store.SetFileCreated(sourceId, fi.CreationTimeUtc);

            store.SaveRawText(sourceId, rawText, result.Extractor);
            store.AddDedupDecision(sourceId, identity, decision.Primary);
            foreach (var a in decision.Annotations)
            {
                store.AddDedupDecision(sourceId, identity, a);
                store.Audit("dedup." + a.Action.ToString().ToLowerInvariant(), identity, a);
                // A note Mindora rewrote itself (a record note after new evidence) is not a disputed source: its own
                // reconciliation entries carry the disagreement. Anything else with changed facts is disputed.
                // Release 1.6.1: a file whose new version changes its own figures (PROJECT_STATE.md, an edited architecture
                // note) is the current version, not a disputed source. Only a conflict with another document disputes it; the
                // version change stays recorded (dedup decision, version history).
                if (a.Action == DedupAction.Conflict && kind != SourceKind.GeneratedNote && !IsVersionConflict(a.Layer, a.RelatedSourceId, sourceId))
                    store.SetEvidenceStatus(sourceId, EvidenceStatus.Disputed);
            }
            if (existing?.EvidenceStatus == EvidenceStatus.Disputed && !decision.Annotations.Any(a => a.Action == DedupAction.Conflict && !IsVersionConflict(a.Layer, a.RelatedSourceId, sourceId)))
                ClearCrossSubjectDisputes(sourceId, identity, title, knowledgeText);

            // Structure / chunk / evaluate. Unchanged chunks keep their ids (and vectors); only changed text is re-indexed.
            var drafts = note is not null ? _chunker.ChunkMarkdown(note.Body) : _chunker.ChunkSegments(result.Segments);
            drafts = Evaluate(drafts);
            var path = fullPath;
            store.ReplaceChunks(sourceId, title, drafts, d => new Provenance
            {
                SourceUri = identity, FilePath = path, Url = result.Metadata.GetValueOrDefault("url"),
                Page = d.Page, Sheet = d.Sheet, Section = d.Section, Timestamp = d.Timestamp
            });
            // A note with no indexable text (e.g. an empty stub) has nothing to embed: it is complete as soon as it is registered.
            var status = drafts.Count == 0 ? SourceStatus.Indexed : SourceStatus.Chunked;
            store.SetSourceStatus(sourceId, status, media: kind is SourceKind.Image or SourceKind.Audio or SourceKind.Video ? MediaStatus.Processed : null);

            // Reconcile: relationships (graph in SQLite)
            if (note is not null)
                store.ReplaceGraph(sourceId,
                    note.Links.Select(l => (l.IsEmbed ? "embed" : "wikilink", l.Target, l.Heading))
                        .Concat(note.MarkdownLinks.Select(u => (u.StartsWith("http") ? "url" : "mdlink", u, (string?)null))),
                    note.Tags, note.Aliases);
            else if (result.Urls.Count > 0)
                store.ReplaceGraph(sourceId, result.Urls.Select(u => ("url", u, (string?)null)), [], []);

            // Knowledge records built from this source may now be outdated (it changed) or recovered (it came back).
            if (evt == "updated")
                foreach (var art in store.ArtifactsDependingOn(identity).Where(a => a.Status == "current"))
                {
                    store.SetArtifactStatus(art.Id, "outdated", $"Source '{identity}' changed (version {(existing?.Version ?? 0) + 1}).");
                    store.Audit("knowledge.outdated", art.CanonicalKey, new { identity });
                }
            if (evt is "restored" or "relocated") EvaluateDependents(identity, lost: false);

            store.Audit("ingest." + decision.Primary.Action.ToString().ToLowerInvariant(), identity,
                new { chunks = drafts.Count, extractor = result.Extractor, annotations = decision.Annotations.Count, @event = evt });
            return new(identity, decision.Primary.Action, status, sourceId, decision.Primary.Reason, drafts.Count) { Event = evt, OldIdentity = oldIdentity, OldPath = oldPath };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Ingestion failed for {Identity}", identity);
            var existing = store.GetSourceByIdentity(identity);
            if (existing is not null) store.SetSourceStatus(existing.Id, SourceStatus.Failed, ex.Message, incrementAttempts: true);
            store.Audit("ingest.error", identity, new { error = ex.Message });
            return new(identity, DedupAction.Skip, SourceStatus.Failed, existing?.Id, ex.Message);
        }
    }

    /// <summary>Evaluate stage: drops fragments with no informational content (separators, lone links); keeps everything else.</summary>
    public static IReadOnlyList<ChunkDraft> Evaluate(IReadOnlyList<ChunkDraft> drafts)
    {
        // A chunk made only of headings (a title-only or empty-headings note) holds no evidence: it is not indexed, so an
        // empty note can never be retrieved and cited as if it supported an answer.
        var kept = drafts.Where(d => d.Text.Count(char.IsLetterOrDigit) >= 12 && !HeadingsOnly(d.Text)).ToList();
        return kept.Select((d, i) => d with { Ordinal = i }).ToList();
    }

    private static bool HeadingsOnly(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).All(l => l.StartsWith('#') || l.StartsWith("**") && l.EndsWith("**"));

    private IngestOutcome Register(SourceRow? existing, string identity, string fullPath, FileInfo fi, string modified, SourceKind kind, SourceStatus status, string error, string hash, MediaStatus? media = null, string? mindoraId = null)
    {
        long id;
        var isNew = existing is null;
        if (existing is null)
        {
            id = store.InsertSource(NewRow(identity, fullPath, fi, modified, kind, Path.GetFileNameWithoutExtension(fullPath), hash, "", 0, status, EvidenceStatus.Unverified, "{}", mindoraId) with { Error = error, MediaStatus = media });
            store.SetFileCreated(id, fi.CreationTimeUtc);
        }
        else
        {
            id = existing.Id;
            store.TouchSource(id, hash, modified, fi.Length);
            store.SetSourceStatus(id, status, error, media, incrementAttempts: status == SourceStatus.Failed);
            if (status is SourceStatus.Failed or SourceStatus.Skipped) store.DeleteChunks(id); // never serve chunks from content we could not re-read
        }
        return new(identity, DedupAction.Create, status, id, error) { Event = isNew ? "created" : null };
    }

    private static SourceRow NewRow(string identity, string fullPath, FileInfo fi, string modified, SourceKind kind, string title, string hash, string fp, ulong simHash, SourceStatus status, EvidenceStatus evidence, string meta, string? mindoraId) => new()
    {
        Identity = identity, Kind = kind, Uri = identity, Path = fullPath, Title = title, ContentHash = hash, Fingerprint = fp, SimHash = simHash,
        SizeBytes = fi.Length, ModifiedAt = modified, Status = status, EvidenceStatus = evidence, MetadataJson = meta, MindoraId = mindoraId
    };

/// <summary>The dedup index without the identity lookup: used to re-decide a file whose earlier attempt failed.</summary>
internal sealed class WithoutIdentity(IDedupIndex inner) : IDedupIndex
{
    public SourceSnapshot? FindByIdentity(string identity) => null;
    public IEnumerable<SourceSnapshot> FindByContentHash(string contentHash) => inner.FindByContentHash(contentHash);
    public IEnumerable<SourceSnapshot> FindByFingerprint(string fingerprint) => inner.FindByFingerprint(fingerprint);
    public IEnumerable<SourceSnapshot> NearDuplicateCandidates(ulong simHash, string title, string identity) => inner.NearDuplicateCandidates(simHash, title, identity);
}
}
