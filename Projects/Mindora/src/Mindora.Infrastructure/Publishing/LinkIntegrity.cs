using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

public sealed record LinkRepairSummary(int NotesChecked, int Updated, int Proposed, int Refused);

/// <summary>
/// Keeps Obsidian links intact after a note or file is renamed or moved outside Obsidian (Obsidian updates links itself
/// only for renames done inside Obsidian). Links that no longer resolve are rewritten to the new name or path:
/// automatically in Mindora-generated notes, and through the publishing policy (normally a proposal) in your own notes.
/// Links that still resolve (a move that kept the file name) are left untouched.
/// </summary>
public sealed partial class LinkIntegrity(Store store, VaultWriter writer, VaultPaths vault)
{
    public LinkRepairSummary AfterRelocation(string oldPath, string newPath)
    {
        if (!vault.IsInside(oldPath) || !vault.IsInside(newPath)) return new(0, 0, 0, 0);
        var oldRel = vault.ToRelative(oldPath);
        var newRel = vault.ToRelative(newPath);
        var isNote = oldRel.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
        var oldName = isNote ? Path.GetFileNameWithoutExtension(oldRel) : Path.GetFileName(oldRel);
        var newName = isNote ? Path.GetFileNameWithoutExtension(newRel) : Path.GetFileName(newRel);
        var oldRelKey = isNote ? oldRel[..^3] : oldRel;
        var newRelKey = isNote ? newRel[..^3] : newRel;

        // A bare name still resolves when the name did not change and stays unique in the vault.
        var bareStillResolves = oldName.Equals(newName, StringComparison.OrdinalIgnoreCase) && NameIsUnique(newName, isNote);
        var newTargetForBare = NameIsUnique(newName, isNote) ? newName : newRelKey;

        var linking = store.Rows("""
            SELECT DISTINCT s.id, s.path FROM links l JOIN sources s ON s.id=l.from_source_id
            WHERE l.kind IN ('wikilink','embed') AND s.status NOT IN ('Missing','Deleted') AND s.path IS NOT NULL
              AND (lower(l.target)=lower($n) OR lower(l.target)=lower($r) OR lower(l.target)=lower($rf))
            """, r => (Id: r.GetInt64(0), Path: r.GetString(1)), ("$n", oldName), ("$r", oldRelKey), ("$rf", oldRel));

        int updated = 0, proposed = 0, refused = 0, checkedN = 0;
        foreach (var (_, path) in linking)
        {
            if (!File.Exists(path) || path.Equals(newPath, StringComparison.OrdinalIgnoreCase)) continue;
            checkedN++;
            var text = File.ReadAllText(path);
            var changed = WikiLink().Replace(text, m =>
            {
                var target = m.Groups["t"].Value.Trim();
                string? replacement = null;
                // A bare name (also a file at the vault root) is resolved by name; a path link by its path.
                if (target.Equals(oldName, StringComparison.OrdinalIgnoreCase) || target.Equals(Path.GetFileName(oldRel), StringComparison.OrdinalIgnoreCase))
                {
                    if (!bareStillResolves) replacement = target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && isNote ? newTargetForBare + ".md" : newTargetForBare;
                }
                else if (target.Equals(oldRelKey, StringComparison.OrdinalIgnoreCase) || target.Equals(oldRel, StringComparison.OrdinalIgnoreCase))
                    replacement = target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? newRel : newRelKey;
                if (replacement is null) return m.Value;
                return m.Value.Replace("[[" + m.Groups["t"].Value, "[[" + replacement);
            });
            if (changed == text) continue;
            var rel = vault.ToRelative(path);
            var r = writer.RequestChange(rel, changed, $"Update links to renamed/moved '{oldName}'",
                $"- `{oldRel}` was renamed or moved to `{newRel}` outside Obsidian.\n- Links to the old name/path no longer resolve; they are pointed at the new location. Nothing else in the note changes.",
                ChangeRisk.Safe, "link-update");
            switch (r.Outcome)
            {
                case "updated":
                    updated++;
                    if (ObsidianParser.Parse(changed).MindoraId is { } mid && store.GetArtifactByKey(mid) is { } art && art.NotePath.Equals(rel, StringComparison.OrdinalIgnoreCase))
                        store.SetArtifactContentHash(art.Id, Fingerprints.Sha256(changed));
                    break;
                case "proposed": proposed++; break;
                case "refused": refused++; break;
            }
        }
        var summary = new LinkRepairSummary(checkedN, updated, proposed, refused);
        if (checkedN > 0) store.Audit("links.after_relocation", newRel, new { from = oldRel, summary.Updated, summary.Proposed, summary.Refused });
        return summary;
    }

    private bool NameIsUnique(string name, bool isNote)
    {
        if (isNote)
            return store.Count("SELECT COUNT(*) FROM sources WHERE kind IN ('VaultNote','GeneratedNote') AND status NOT IN ('Missing','Deleted') AND path IS NOT NULL AND (lower(path) LIKE '%\\' || lower($n) || '.md')", ("$n", name)) <= 1;
        return Directory.EnumerateFiles(vault.Root, name, SearchOption.AllDirectories).Take(2).Count() <= 1;
    }

    [GeneratedRegex(@"(?<!`)!?\[\[(?<t>[^\]|#\r\n]+)(?:#[^\]|\r\n]*)?(?:\|[^\]\r\n]*)?\]\]")]
    private static partial Regex WikiLink();
}
