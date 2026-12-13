using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

/// <summary>
/// Shared rules for (re)publishing a Mindora-generated note so that renames, moves, deletions and manual edits made in
/// Obsidian are respected: the note is found where the user put it, a deleted note is not recreated, and a note the
/// user moved out of the knowledge folder is only changed through a proposal.
/// </summary>
public sealed class GeneratedNotes(MindoraOptions options, Store store, VaultWriter writer, VaultPaths vault)
{
    public string KnowledgePrefix => options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/";

    /// <summary>The vault-relative path where the note of this knowledge record currently is, or null when it is not in the vault.</summary>
    public string? LivePath(ArtifactRow? art)
    {
        if (art is null) return null;
        if (HasNote(art.NotePath, art.CanonicalKey)) return art.NotePath;
        // The user moved or renamed it: follow the note by its mindora_id.
        if (store.SourceByMindoraId(art.CanonicalKey) is { Path: { } p } && File.Exists(p) && vault.IsInside(p))
        {
            var rel = vault.ToRelative(p);
            store.SetArtifactPath(art.Id, rel);
            return rel;
        }
        // Not registered yet (for example right after the knowledge folder was moved, before the next scan): look for the
        // note by its mindora_id in the knowledge folder, so a second copy is never created next to it.
        if (FindInKnowledgeFolder(art.CanonicalKey) is { } found)
        {
            store.SetArtifactPath(art.Id, found);
            return found;
        }
        return null;
    }

    private string? FindInKnowledgeFolder(string key)
    {
        var dir = vault.Resolve(KnowledgePrefix.TrimEnd('/'));
        if (!Directory.Exists(dir)) return null;
        var needle = "mindora_id: " + NoteBuilder.Yaml(key);
        foreach (var f in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
        {
            try
            {
                using var r = new StreamReader(f);
                var head = new char[1024];
                var n = r.Read(head, 0, head.Length);
                if (new string(head, 0, n).Contains(needle, StringComparison.Ordinal)) return vault.ToRelative(f);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private bool HasNote(string rel, string key)
    {
        try
        {
            var full = vault.Resolve(rel);
            return File.Exists(full) && ObsidianParser.Parse(File.ReadAllText(full)).MindoraId == key;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Writes the note for a knowledge record. Returns the write result and the path used. A record whose note the user
    /// deleted is skipped; a note the user moved outside the knowledge folder gets a proposal instead of a direct write.
    /// </summary>
    public (WriteResult Result, string Path) Publish(string key, string kind, string title, string newRelPath, string body, string fingerprint, string reason, IEnumerable<(string Ref, string Role)> sources)
    {
        var art = store.GetArtifactByKey(key);
        if (art is { Status: "note-deleted" })
            return (new WriteResult("skipped", art.NotePath, null, "You deleted this note in the vault; Mindora keeps the knowledge record and does not recreate it."), art.NotePath);
        if (art is { Status: "retired" })
            return (new WriteResult("skipped", art.NotePath, null, "This note was retired by the knowledge-folder cleanup; it is not written again."), art.NotePath);

        var live = LivePath(art);
        WriteResult result;
        string path;
        if (live is not null && !live.StartsWith(KnowledgePrefix, StringComparison.OrdinalIgnoreCase))
        {
            // Moved by the user into their own folders: respect that, propose the update.
            path = live;
            var full = vault.Resolve(live);
            var current = File.ReadAllText(full);
            if (Fingerprints.Sha256(current) == Fingerprints.Sha256(body)) result = new("unchanged", live, null, "Content identical.");
            else
            {
                var pid = writer.Propose("generated-note-update", live, current, body, $"Update '{title}' (you moved this note out of the knowledge folder)", reason, ChangeRisk.Substantial);
                result = new("proposed", live, pid, "Note lives outside the knowledge folder; update proposed for approval.");
            }
        }
        else
        {
            path = live ?? newRelPath;
            result = writer.WriteGeneratedNote(path, body, reason, live is not null ? art!.ContentHash : null);
        }

        if (result.Outcome is "created" or "updated" or "unchanged" or "dry-run")
        {
            store.UpsertArtifact(key, kind, title, path, Fingerprints.Sha256(body), fingerprint, result.Outcome == "dry-run" ? "planned" : "current");
            var id = store.GetArtifactByKey(key)!.Id;
            foreach (var (r, role) in sources) store.AddArtifactSource(id, r, role);
            store.ResolveFlags(key, "lost-only-source");
            store.ResolveFlags(key, "needs-review");
        }
        return (result, path);
    }

    /// <summary>
    /// Records a note that failed the quality gate: nothing is written (an existing note is left as it is), the record is
    /// marked "needs-review" with the reasons, and a flag is raised. It is never reported as published.
    /// </summary>
    public WriteResult RecordNeedsReview(string key, string kind, string title, string intendedPath, string fingerprint, Core.Quality.GateResult gate, IEnumerable<(string Ref, string Role)> sources)
    {
        var art = store.GetArtifactByKey(key);
        var live = LivePath(art);
        var path = live ?? art?.NotePath ?? intendedPath;
        if (art is null) store.UpsertArtifact(key, kind, title, path, "", fingerprint, "needs-review");
        var id = store.GetArtifactByKey(key)!.Id;
        // A note that is already in the vault is kept, but marked so you can see it needs review (no new empty note is made).
        if (live is not null && art is not null && live.StartsWith(KnowledgePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var current = File.ReadAllText(vault.Resolve(live));
            if (Fingerprints.Sha256(current) == art.ContentHash && !current.Contains("[!warning] Needs review", StringComparison.Ordinal))
            {
                var marked = MarkNeedsReview(current, gate);
                var w = writer.WriteGeneratedNote(live, marked, "marked as needing review: " + gate.Summary, art.ContentHash);
                if (w.Written) store.SetArtifactContentHash(id, Fingerprints.Sha256(marked));
            }
        }
        store.SetArtifactStatus(id, "needs-review", gate.Summary);
        foreach (var (r, role) in sources) store.AddArtifactSource(id, r, role);
        store.Flag(key, "needs-review", gate.Summary);
        store.Audit("publish.needs_review", path, new { key, problems = gate.Problems });
        return new WriteResult("needs-review", path, null, "Not published: the note did not pass the quality check (" + gate.Summary + ").");
    }

    /// <summary>Adds a "needs review" status to the frontmatter and a warning callout under the title. Nothing else changes.</summary>
    public static string MarkNeedsReview(string note, Core.Quality.GateResult gate)
    {
        var callout = "> [!warning] Needs review\n> Mindora could not build a complete note from the source: " + gate.Summary +
                      ".\n> Nothing was invented to fill the gap. Open the original source, and complete or delete this note.\n\n";
        var text = System.Text.RegularExpressions.Regex.Replace(note, @"\A---\n", "---\nmindora_quality: \"needs-review\"\n");
        var h1 = System.Text.RegularExpressions.Regex.Match(text, @"^# .*\n\n?", System.Text.RegularExpressions.RegexOptions.Multiline);
        return h1.Success ? text.Insert(h1.Index + h1.Length, callout) : text + "\n" + callout;
    }

    /// <summary>Unchanged when the record is current, its note is in place and the content (fingerprint) is identical.</summary>
    public bool IsUpToDate(string key, string fingerprint) =>
        store.GetArtifactByKey(key) is { Status: "current" } art && art.Fingerprint == fingerprint && LivePath(art) is not null;
}
