using System.Text;
using Mindora.Core;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Sync;

public sealed record ReportSection(string Name, long Count, string Severity, string Explanation, IReadOnlyList<string> Examples);

public sealed record SyncHealthReport(string GeneratedAt, bool Healthy, IReadOnlyDictionary<string, long> Registry, IReadOnlyList<ReportSection> Sections, IReadOnlyDictionary<string, string?> Runtime)
{
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Mindora synchronization report").AppendLine();
        sb.AppendLine($"Generated {GeneratedAt}. Overall: **{(Healthy ? "in sync" : "needs attention")}**.").AppendLine();
        sb.AppendLine("## Registry").AppendLine();
        foreach (var (k, v) in Registry) sb.AppendLine($"- {k}: {v}");
        sb.AppendLine().AppendLine("## Checks").AppendLine();
        sb.AppendLine("| Check | Count | Level | Meaning |").AppendLine("|---|---:|---|---|");
        foreach (var s in Sections) sb.AppendLine($"| {s.Name} | {s.Count} | {s.Severity} | {s.Explanation} |");
        foreach (var s in Sections.Where(s => s.Count > 0 && s.Examples.Count > 0))
        {
            sb.AppendLine().AppendLine($"### {s.Name}").AppendLine();
            foreach (var e in s.Examples) sb.AppendLine($"- {e.Replace("|", "\\|")}");
            if (s.Count > s.Examples.Count) sb.AppendLine($"- … and {s.Count - s.Examples.Count} more");
        }
        sb.AppendLine().AppendLine("## Runtime").AppendLine();
        foreach (var (k, v) in Runtime) sb.AppendLine($"- {k}: {v ?? "n/a"}");
        return sb.ToString();
    }
}

/// <summary>
/// Diagnostic report of the synchronization state: what is missing, unindexed, stale, duplicated, orphaned or broken,
/// which knowledge lost its sources, and what changed on disk since the last pass. Read-only: it changes nothing.
/// </summary>
public sealed class SyncReport(MindoraOptions options, Store store, IngestionPipeline pipeline, VaultScanner scanner, VaultPaths vault, IEmbeddingProvider embedder)
{
    private const int Sample = 15;

    public SyncHealthReport Build(bool checkDisk = true)
    {
        var sections = new List<ReportSection>();
        var registry = store.Rows("SELECT status, COUNT(*) FROM sources WHERE kind <> 'ConversationTurn' GROUP BY status ORDER BY status", r => (r.GetString(0), r.GetInt64(1)))
            .ToDictionary(x => "sources " + x.Item1.ToLowerInvariant(), x => x.Item2);
        registry["chunks"] = store.Count("SELECT COUNT(*) FROM chunks");
        registry["knowledge records"] = store.Count("SELECT COUNT(*) FROM artifacts");
        registry["path changes recorded"] = store.Count("SELECT COUNT(*) FROM source_paths");

        // Sources
        var retention = options.Sync.MissingRetentionDays;
        var missing = store.Rows("SELECT identity, missing_since FROM sources WHERE status='Missing' ORDER BY missing_since", r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
        sections.Add(new("Missing sources", missing.Count, missing.Count > 0 ? "warning" : "ok",
            $"Files that disappeared; recoverable (restore or move back) until the {retention}-day retention ends.",
            missing.Take(Sample).Select(m => $"{m.Item1} (missing since {m.Item2?[..10]}, {DaysLeft(m.Item2, retention)} day(s) left)").ToList()));
        sections.Add(Query("Deleted sources", "info", "Missing longer than the retention period; history and audit kept, content purged if configured.",
            "SELECT identity FROM sources WHERE status='Deleted'"));
        sections.Add(Query("Unindexed sources", "warning", "Registered or extracted but not yet chunked (waiting, or interrupted).",
            "SELECT identity || ' (' || status || ')' FROM sources WHERE status IN ('Registered','Extracted') AND kind <> 'ConversationTurn'"));
        sections.Add(Query("Failed files", "warning", "Extraction failed; retried on change. Open the file to check it is readable.",
            "SELECT identity || ': ' || COALESCE(error,'') FROM sources WHERE status='Failed'"));

        // Indexes
        var model = embedder.Model;
        sections.Add(Query("Chunks without current embedding", "info", $"Chunks not yet in the vector index for '{model}' (normal right after changes; the indexer catches up).",
            "SELECT s.identity || ' #' || c.ordinal FROM chunks c JOIN sources s ON s.id=c.source_id LEFT JOIN vector_sync v ON v.chunk_id=c.id WHERE v.chunk_id IS NULL OR v.chunk_hash <> c.chunk_hash OR v.model <> $m",
            ("$m", model)));
        sections.Add(Query("Stale vectors awaiting removal", "info", "Vectors of removed or changed chunks queued for deletion from Qdrant.",
            "SELECT CAST(chunk_id AS TEXT) FROM vector_tombstones"));
        sections.Add(Query("Orphaned index entries", "error", "Chunks of sources that are missing, deleted or linked duplicates (should be none).",
            "SELECT s.identity FROM chunks c JOIN sources s ON s.id=c.source_id WHERE s.status IN ('Missing','Deleted') OR s.linked_to_source_id IS NOT NULL"));
        sections.Add(Query("Lexical index out of step", "error", "Rows in the full-text index without a chunk, or chunks missing from it (should be none).",
            "SELECT 'fts rowid ' || rowid FROM chunks_fts WHERE rowid NOT IN (SELECT id FROM chunks) UNION ALL SELECT 'chunk ' || id FROM chunks WHERE id NOT IN (SELECT rowid FROM chunks_fts)"));

        // Duplicates
        sections.Add(Query("Duplicate files", "info", "Exact or near-duplicate copies linked to one canonical source (indexed once).",
            "SELECT d.identity || ' = ' || c.identity FROM sources d JOIN sources c ON c.id=d.linked_to_source_id WHERE d.status NOT IN ('Missing','Deleted')"));
        sections.Add(Query("Duplicate generated notes", "warning", "Two live notes carry the same mindora_id (a copy was made); keep one.",
            "SELECT mindora_id || ': ' || group_concat(identity, ', ') FROM sources WHERE mindora_id IS NOT NULL AND status NOT IN ('Missing','Deleted') GROUP BY mindora_id HAVING COUNT(*) > 1"));

        // Obsidian links
        var names = checkDisk ? VaultFileIndex() : null;
        var unresolved = store.Rows("""
            SELECT s.identity, l.kind, l.target FROM links l JOIN sources s ON s.id=l.from_source_id
            WHERE l.kind IN ('wikilink','embed') AND l.target_source_id IS NULL AND l.target <> '' AND s.status NOT IN ('Missing','Deleted')
            """, r => (From: r.GetString(0), Kind: r.GetString(1), Target: r.GetString(2)))
            .Where(l => names is null || !names.Contains(Norm(l.Target))).ToList();
        var broken = unresolved.Where(l => l.Kind == "wikilink").ToList();
        var embeds = unresolved.Where(l => l.Kind == "embed").ToList();
        sections.Add(new("Broken wikilinks", broken.Count, broken.Count > 0 ? "warning" : "ok", "[[Links]] whose target note or file does not exist in the vault.",
            broken.Take(Sample).Select(l => $"{l.From} → [[{l.Target}]]").ToList()));
        sections.Add(new("Missing embeds", embeds.Count, embeds.Count > 0 ? "warning" : "ok", "![[Embeds]] whose file does not exist in the vault.",
            embeds.Take(Sample).Select(l => $"{l.From} → ![[{l.Target}]]").ToList()));
        sections.Add(Query("Orphaned generated notes", "info", "Mindora notes with no links in or out (consider linking them from a project note).",
            """
            SELECT s.identity FROM sources s WHERE s.kind='GeneratedNote' AND s.status NOT IN ('Missing','Deleted')
              AND NOT EXISTS (SELECT 1 FROM links l WHERE l.from_source_id=s.id AND l.kind IN ('wikilink','embed'))
              AND NOT EXISTS (SELECT 1 FROM links l WHERE l.target_source_id=s.id)
            """));
        sections.Add(Query("Invalid frontmatter", "warning", "Notes whose YAML frontmatter could not be parsed (Obsidian will not read their properties).",
            "SELECT identity FROM sources WHERE kind IN ('VaultNote','GeneratedNote') AND status NOT IN ('Missing','Deleted') AND json_extract(metadata_json,'$.frontmatter_valid') = 0"));

        // Knowledge
        sections.Add(Query("Knowledge without source references", "warning", "Generated knowledge records with no recorded source.",
            "SELECT a.note_path FROM artifacts a WHERE NOT EXISTS (SELECT 1 FROM artifact_sources x WHERE x.artifact_id=a.id)"));
        foreach (var (status, sev, text) in new[]
        {
            ("outdated", "warning", "Generated notes whose source changed since they were written (refreshed on the next publish)."),
            ("source-missing", "warning", "Notes whose only supporting source is missing (kept; flagged for review)."),
            ("source-deleted", "warning", "Notes whose only supporting source was deleted after retention (kept as history)."),
            ("note-deleted", "info", "Generated notes you deleted; Mindora keeps the record and does not recreate them.")
        })
            sections.Add(Query($"Knowledge: {status}", sev, text, "SELECT note_path || COALESCE(' (' || status_reason || ')', '') FROM artifacts WHERE status=$s", ("$s", status)));
        sections.Add(Query("Open review flags", "warning", "Items waiting for a decision (lost sources, deleted notes).", "SELECT kind || ': ' || detail FROM knowledge_flags WHERE resolved_at IS NULL"));
        sections.Add(Query("Pending proposals", "info", "Changes to your own notes waiting for approval in the proposals folder.", "SELECT target_path || ': ' || summary FROM proposals WHERE status='pending'"));

        // Out of step with disk (metadata only, no hashing)
        if (checkDisk)
        {
            var changed = new List<string>();
            var unregistered = new List<string>();
            var known = store.Rows("SELECT identity, size_bytes, modified_at, status FROM sources WHERE path IS NOT NULL AND kind <> 'ConversationTurn'",
                r => (Identity: r.GetString(0), Size: r.GetInt64(1), Modified: r.IsDBNull(2) ? null : r.GetString(2), Status: r.GetString(3)))
                .ToDictionary(x => x.Identity, StringComparer.OrdinalIgnoreCase);
            foreach (var f in pipeline.DiscoverAll(CancellationToken.None))
            {
                var id = pipeline.IdentityFor(f.FullPath);
                if (!known.TryGetValue(id, out var k)) unregistered.Add(id);
                else if (k.Status is "Missing" or "Deleted" || k.Size != f.Size || k.Modified != f.ModifiedUtc.ToString("o")) changed.Add(id);
            }
            var gone = known.Values.Count(k => k.Status is not ("Missing" or "Deleted") && store.GetSourceByIdentity(k.Identity)?.Path is { } p && !File.Exists(p));
            sections.Add(new("Changed on disk, not yet synchronized", changed.Count, changed.Count > 0 ? "info" : "ok", "Edited, restored or replaced since the last pass (picked up by the watcher or the next reconciliation).", changed.Take(Sample).ToList()));
            sections.Add(new("New on disk, not yet registered", unregistered.Count, unregistered.Count > 0 ? "info" : "ok", "Eligible files Mindora has not seen yet.", unregistered.Take(Sample).ToList()));
            sections.Add(new("Removed on disk, not yet marked missing", gone, gone > 0 ? "info" : "ok", "Files deleted or moved since the last pass.", []));
        }

        // Jobs
        sections.Add(Query("Failed jobs", "warning", "Background jobs that gave up after retries.", "SELECT kind || ' ' || dedupe_key || ': ' || COALESCE(last_error,'') FROM jobs WHERE status='failed'"));

        var runtime = new Dictionary<string, string?>
        {
            ["watcher"] = store.GetSetting("watcher.state"),
            ["watcher last overflow"] = store.GetSetting("watcher.last_overflow"),
            ["last reconciliation"] = store.GetSetting("sync.last_reconcile"),
            ["last incremental sync"] = store.GetSetting("sync.last_incremental"),
            ["missing retention (days)"] = retention.ToString(),
            ["disk free (MB)"] = PortfolioSync.FreeDiskMb(options.DataPath).ToString(),
            ["temp folder (MB)"] = (FolderBytes(options.TempPath) / (1024 * 1024)).ToString(),
            ["database (MB)"] = (File.Exists(options.DatabasePath) ? new FileInfo(options.DatabasePath).Length / (1024 * 1024) : 0).ToString()
        };
        var healthy = sections.All(s => s.Count == 0 || s.Severity is "ok" or "info");
        return new(DateTime.Now.ToString("yyyy-MM-dd HH:mm"), healthy, registry, sections, runtime);
    }

    public string WriteMarkdown(SyncHealthReport report)
    {
        var dir = Path.Combine(options.DataPath, "reports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "sync-report.md");
        File.WriteAllText(path, report.ToMarkdown());
        return path;
    }

    private ReportSection Query(string name, string severity, string explanation, string sql, params (string, object?)[] args)
    {
        var rows = store.Rows(sql, r => r.IsDBNull(0) ? "" : r.GetString(0), args);
        return new(name, rows.Count, rows.Count == 0 ? "ok" : severity, explanation, rows.Take(Sample).ToList());
    }

    private static long DaysLeft(string? since, int retention) =>
        since is null ? retention : Math.Max(0, (long)Math.Ceiling(retention - (DateTime.UtcNow - DateTime.Parse(since, null, System.Globalization.DateTimeStyles.RoundtripKind)).TotalDays));

    private static string Norm(string target) => target.Replace('\\', '/').Trim().ToLowerInvariant();

    /// <summary>Every file in the vault by name, name without extension, relative path and relative path without extension.</summary>
    private HashSet<string> VaultFileIndex()
    {
        var set = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(vault.Root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var sd in Directory.EnumerateDirectories(dir))
                    if (!scanner.IsExcluded(Path.GetRelativePath(vault.Root, sd) + "/x") && !new DirectoryInfo(sd).Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push(sd);
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    var rel = Norm(Path.GetRelativePath(vault.Root, f));
                    set.Add(rel);
                    set.Add(Norm(Path.GetFileName(f)));
                    if (rel.EndsWith(".md")) { set.Add(rel[..^3]); set.Add(Norm(Path.GetFileNameWithoutExtension(f))); }
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        }
        return set;
    }

    private static long FolderBytes(string path)
    {
        if (!Directory.Exists(path)) return 0;
        try { return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }); }
        catch { return 0; }
    }
}
