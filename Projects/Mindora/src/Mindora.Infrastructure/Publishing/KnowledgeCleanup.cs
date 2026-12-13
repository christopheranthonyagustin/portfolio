using System.Text;
using System.Text.Json;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

public sealed record CleanupEntry(string Path, long Bytes, string Sha256, string Action, string Reason, long? ArtifactId, string? ArtifactKind, string Category = "");

public sealed record CleanupPlan(string KnowledgeFolder, DateTime TakenAt, List<CleanupEntry> Entries, bool Fresh = false)
{
    public IEnumerable<CleanupEntry> Delete => Entries.Where(e => e.Action == CleanupAction.Delete);
    public IEnumerable<CleanupEntry> Keep => Entries.Where(e => e.Action != CleanupAction.Delete);
}

public static class CleanupAction
{
    /// <summary>Removed from the vault (a verified copy is kept in the cleanup backup folder first).</summary>
    public const string Delete = "delete";
    public const string Keep = "keep", Uncertain = "keep-uncertain";
}

/// <summary>What a file in the knowledge folder is.</summary>
public static class CleanupCategory
{
    public const string Generated = "Mindora note, unedited", Edited = "Mindora note, edited by you", Transcript = "evidence transcript",
        Marker = "Mindora marker, no record", Elsewhere = "Mindora marker, record points elsewhere", Retired = "already retired",
        Stub = "empty stub", Own = "your own note", Config = ".obsidian configuration", Proposal = "proposal", Other = "other file", Unreadable = "unreadable";
}

/// <summary>
/// Cleans the knowledge folder. Two modes:
/// <list type="bullet">
/// <item>Generated (default): removes only notes Mindora generated and you never edited — a mindora_id, a Mindora record
/// pointing at exactly this file, and a SHA-256 equal to the hash Mindora recorded. Transcripts, stubs, your notes, edited
/// notes and notes without a record are kept.</item>
/// <item>Fresh: everything except .obsidian leaves the knowledge folder, so it starts empty. Your own, edited and uncertain
/// files leave too, but only into the backup folder.</item>
/// </list>
/// In both modes every removed file is first copied into the cleanup backup folder and the copy is verified by SHA-256.
/// Records of removed generated notes are marked "retired" (never "deleted by you"), so they are not written again;
/// transcript records are reset to "planned", so the transcripts are written again from the database.
/// </summary>
public sealed class KnowledgeCleanup(MindoraOptions options, Store store, VaultPaths vault)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Knowledge => options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/');
    private string Proposals => options.Publishing.ProposalsFolder.Replace('\\', '/').Trim('/');

    public CleanupPlan Plan(bool fresh = false)
    {
        var root = vault.Resolve(Knowledge);
        var entries = new List<CleanupEntry>();
        if (Directory.Exists(root))
            foreach (var full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                entries.Add(Classify(full, fresh));
        return new(Knowledge, DateTime.UtcNow, entries, fresh);
    }

    private CleanupEntry Classify(string full, bool fresh)
    {
        var rel = vault.ToRelative(full);
        var inside = rel[(Knowledge.Length + 1)..];
        var bytes = new FileInfo(full).Length;
        var sha = Fingerprints.Sha256File(full);
        // In fresh mode everything goes, except Obsidian's own configuration.
        CleanupEntry Entry(string category, string reason, string keepAction = CleanupAction.Keep, ArtifactRow? a = null) =>
            new(rel, bytes, sha, fresh && category != CleanupCategory.Config ? CleanupAction.Delete : keepAction,
                fresh && category != CleanupCategory.Config ? category + ": moved to the backup" : reason, a?.Id, a?.Kind, category);

        if (inside.Split('/').Any(p => p.StartsWith('.'))) return Entry(CleanupCategory.Config, "Obsidian or tool configuration");
        if (inside.StartsWith("Evidence/", StringComparison.OrdinalIgnoreCase))
            return Entry(CleanupCategory.Transcript, "evidence (conversation transcripts are kept)", a: ArtifactAt(full, rel));
        if (rel.StartsWith(Proposals + "/", StringComparison.OrdinalIgnoreCase)) return Entry(CleanupCategory.Proposal, "proposal awaiting your decision");
        if (!full.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return Entry(CleanupCategory.Other, "not a note");
        if (bytes <= 1) return Entry(CleanupCategory.Stub, "empty stub (not written by Mindora)");

        string text;
        try { text = File.ReadAllText(full); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Entry(CleanupCategory.Unreadable, "could not be read: " + e.Message, CleanupAction.Uncertain); }
        var mid = ObsidianParser.Parse(text).MindoraId;
        if (mid is null) return Entry(CleanupCategory.Own, "your own note (no mindora_id)");
        var art = store.GetArtifactByKey(mid);
        if (art is null) return Entry(CleanupCategory.Marker, "has a Mindora marker but no Mindora record", CleanupAction.Uncertain);
        if (!string.Equals(art.NotePath.Replace('\\', '/'), rel, StringComparison.OrdinalIgnoreCase))
            return Entry(CleanupCategory.Elsewhere, $"Mindora's record points at another file ({art.NotePath})", CleanupAction.Uncertain);
        if (art.Status == "retired") return Entry(CleanupCategory.Retired, "already retired", CleanupAction.Uncertain, art);
        if (string.IsNullOrEmpty(art.ContentHash) || Fingerprints.Sha256(text) != art.ContentHash)
            return Entry(CleanupCategory.Edited, "edited since Mindora wrote it (hash differs)", CleanupAction.Keep, art);
        return new(rel, bytes, sha, CleanupAction.Delete, fresh ? CleanupCategory.Generated + ": moved to the backup" : "Mindora-generated and unchanged since Mindora wrote it",
            art.Id, art.Kind, CleanupCategory.Generated);
    }

    /// <summary>The record of a transcript, when it points at exactly this file.</summary>
    private ArtifactRow? ArtifactAt(string full, string rel)
    {
        try
        {
            var mid = ObsidianParser.Parse(File.ReadAllText(full)).MindoraId;
            return mid is not null && store.GetArtifactByKey(mid) is { } a && string.Equals(a.NotePath.Replace('\\', '/'), rel, StringComparison.OrdinalIgnoreCase) ? a : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Removes the planned files. Refuses unless classified-note and document-note publishing are off (otherwise the notes
    /// would come back). Each file is re-checked right before removal: a file that changed since the plan is kept.
    /// </summary>
    /// <param name="keepCopies">False only on your explicit request: files are removed without a copy and cannot be restored.</param>
    public (int Deleted, int Skipped, string BackupFolder) Apply(CleanupPlan plan, string backupFolder, bool keepCopies = true)
    {
        if (options.Publishing.ClassifiedConversationNotes || options.Publishing.PublishDocuments)
            throw new InvalidOperationException("Turn off Publishing.ClassifiedConversationNotes and Publishing.PublishDocuments in config.json first; otherwise Mindora would write these notes again.");
        Directory.CreateDirectory(backupFolder);
        var copies = Path.Combine(backupFolder, "files");
        int deleted = 0, skipped = 0;
        var log = new List<object>();
        foreach (var e in plan.Delete)
        {
            var full = vault.Resolve(e.Path);
            var now = File.Exists(full) ? Classify(full, plan.Fresh) : null;
            if (now is null || now.Action != CleanupAction.Delete || now.Sha256 != e.Sha256)
            {
                skipped++;
                log.Add(new { e.Path, result = "kept", reason = now is null ? "no longer there" : "changed since the plan: " + now.Reason });
                continue;
            }
            string? copy = null;
            if (keepCopies)
            {
                copy = Path.Combine(copies, e.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(full, copy, overwrite: true);
                if (Fingerprints.Sha256File(copy) != e.Sha256) throw new IOException($"Backup copy of '{e.Path}' does not match; stopped before removing it.");
            }
            File.Delete(full);
            if (e.ArtifactId is { } id)
            {
                if (e.ArtifactKind == TranscriptPublisher.ArtifactKindName)
                    store.SetArtifactStatus(id, "planned", "Transcript removed by the fresh knowledge-folder cleanup; written again from the database.");
                else if (e.Category is CleanupCategory.Generated or CleanupCategory.Edited)
                    store.SetArtifactStatus(id, "retired", "Removed by the knowledge-folder cleanup" + (keepCopies ? " (copy in " + backupFolder + ")" : " (no copy kept, at your request)") + "; replaced by records and dashboards.");
            }
            store.Audit("knowledge.cleanup.removed", e.Path, new { e.ArtifactId, e.Category, e.Sha256, backup = copy });
            log.Add(new { e.Path, e.Category, result = "removed", backup = copy });
            deleted++;
        }
        // Folders left empty by the removal (never the knowledge folder itself).
        foreach (var dir in plan.Delete.Select(e => Path.GetDirectoryName(vault.Resolve(e.Path))!).Distinct().OrderByDescending(d => d.Length))
            RemoveIfEmpty(dir);
        File.WriteAllText(Path.Combine(backupFolder, "removed.json"), JsonSerializer.Serialize(log, Json));
        store.Audit("knowledge.cleanup.applied", Knowledge, new { fresh = plan.Fresh, removed = deleted, skipped, copies = keepCopies, backup = backupFolder });
        return (deleted, skipped, backupFolder);
    }

    private void RemoveIfEmpty(string dir)
    {
        var root = Path.GetFullPath(vault.Resolve(Knowledge));
        for (var d = Path.GetFullPath(dir); d.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d)!)
        {
            if (!Directory.Exists(d) || Directory.EnumerateFileSystemEntries(d).Any()) return;
            Directory.Delete(d);
        }
    }

    /// <summary>A listing of the knowledge folder (path, bytes, SHA-256), for before/after comparison.</summary>
    public string Listing()
    {
        var root = vault.Resolve(Knowledge);
        var sb = new StringBuilder("path\tbytes\tsha256\n");
        if (Directory.Exists(root))
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                sb.Append(vault.ToRelative(f)).Append('\t').Append(new FileInfo(f).Length).Append('\t').Append(Fingerprints.Sha256File(f)).Append('\n');
        return sb.ToString();
    }

    public static string Report(CleanupPlan plan, bool applied)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Knowledge folder cleanup ({(plan.Fresh ? "fresh" : "generated notes only")}) — {(applied ? "applied" : "dry run")} ({plan.TakenAt:yyyy-MM-dd HH:mm} UTC)");
        sb.AppendLine();
        sb.AppendLine(plan.Fresh
            ? $"Folder: `{plan.KnowledgeFolder}`. Fresh: every file except .obsidian leaves the folder. Each one is copied to the cleanup backup folder and the copy is checked by SHA-256 before the file is removed."
            : $"Folder: `{plan.KnowledgeFolder}`. Rule: remove only files with a mindora_id whose Mindora record points at this file and whose SHA-256 equals the hash Mindora recorded (never edited). Everything else is kept.");
        sb.AppendLine();
        sb.AppendLine("| Folder | Remove | Keep | Keep (uncertain) |");
        sb.AppendLine("|---|---:|---:|---:|");
        foreach (var g in plan.Entries.GroupBy(e => Top(plan.KnowledgeFolder, e.Path)).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine($"| {g.Key} | {g.Count(e => e.Action == CleanupAction.Delete)} | {g.Count(e => e.Action == CleanupAction.Keep)} | {g.Count(e => e.Action == CleanupAction.Uncertain)} |");
        sb.AppendLine($"| **Total** | **{plan.Delete.Count()}** | **{plan.Entries.Count(e => e.Action == CleanupAction.Keep)}** | **{plan.Entries.Count(e => e.Action == CleanupAction.Uncertain)}** |");
        sb.AppendLine();
        sb.AppendLine("| Kind of file | Remove | Keep |");
        sb.AppendLine("|---|---:|---:|");
        foreach (var g in plan.Entries.GroupBy(e => e.Category).OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count(e => e.Action == CleanupAction.Delete)} | {g.Count(e => e.Action != CleanupAction.Delete)} |");
        foreach (var (title, action) in new[] { ("Remove", CleanupAction.Delete), ("Keep (uncertain)", CleanupAction.Uncertain), ("Keep", CleanupAction.Keep) })
        {
            sb.AppendLine();
            sb.AppendLine($"## {title}");
            sb.AppendLine();
            sb.AppendLine("| Path | Bytes | Record | Reason | SHA-256 (12) |");
            sb.AppendLine("|---|---:|---|---|---|");
            foreach (var e in plan.Entries.Where(e => e.Action == action))
                sb.AppendLine($"| {e.Path[(plan.KnowledgeFolder.Length + 1)..].Replace("|", "\\|")} | {e.Bytes} | {(e.ArtifactId is null ? "" : $"{e.ArtifactId} {e.ArtifactKind}")} | {e.Reason} | {e.Sha256[..12]} |");
        }
        return sb.ToString();
    }

    private static string Top(string knowledge, string rel)
    {
        var inside = rel[(knowledge.Length + 1)..];
        var i = inside.IndexOf('/');
        return i < 0 ? "(top level)" : inside[..i];
    }

    public string ToJson(CleanupPlan plan) => JsonSerializer.Serialize(plan, Json);
}
