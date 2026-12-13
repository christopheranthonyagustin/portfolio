using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Publishing;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

public sealed record RefinementSummary(int NotesReviewed, int LinkFixes, int ConflictNotices, int AutoApplied, int Proposed, int Refused);

/// <summary>
/// Reviews existing notes and refines them under the publishing policy. Every refinement is evidence-backed and
/// preserves the original wording (corrections are added as notices, not silent rewrites).
///  - Safe: repair a broken [[wikilink]] whose target exists under a uniquely matching name (case/separator difference).
///  - Substantial: add a "possibly outdated / conflicting" notice when a newer source contradicts the note.
/// </summary>
public sealed partial class NoteRefiner(Store store, VaultWriter writer, VaultPaths vault)
{
    public RefinementSummary Run(string? onlyRelativePrefix = null)
    {
        int reviewed = 0, fixes = 0, notices = 0, auto = 0, proposed = 0, refused = 0;
        var notes = store.ListSources(SourceKind.VaultNote).Where(s => s.Path is not null && s.Status != SourceStatus.Missing && s.LinkedToSourceId is null).ToList();
        var nameIndex = BuildNameIndex();

        foreach (var s in notes)
        {
            var rel = vault.ToRelative(s.Path!);
            if (onlyRelativePrefix is not null && !rel.StartsWith(onlyRelativePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(s.Path)) continue;
            reviewed++;
            var text = File.ReadAllText(s.Path!);
            var updated = text;
            var evidence = new List<string>();

            foreach (Match m in WikiLink().Matches(text))
            {
                var target = m.Groups["t"].Value.Trim();
                if (nameIndex.Exact.Contains(target)) continue;
                var key = Key(target);
                if (!nameIndex.Loose.TryGetValue(key, out var candidates) || candidates.Count != 1) continue;
                var actual = candidates[0];
                if (actual == target) continue;
                var replacement = m.Value.Replace("[[" + m.Groups["t"].Value, "[[" + actual);
                updated = updated.Replace(m.Value, replacement);
                evidence.Add($"`[[{target}]]` does not resolve; the vault contains exactly one note named `{actual}` (differs only in case/separators).");
            }

            if (updated != text)
            {
                fixes += evidence.Count;
                var r = writer.RequestChange(rel, updated, $"Repair {evidence.Count} broken link(s)", string.Join("\n", evidence.Select(e => "- " + e)), ChangeRisk.Safe, "link-repair");
                Count(r, ref auto, ref proposed, ref refused);
                text = r.Outcome == "updated" ? updated : text;
            }

            // Evidence-backed conflict notices from the deduplication engine.
            var conflicts = store.DedupDecisions(s.Id).Where(d => d.Action == nameof(DedupAction.Conflict) && d.Related is not null).ToList();
            foreach (var c in conflicts)
            {
                var other = store.GetSource(c.Related!.Value);
                if (other?.Path is null) continue;
                var otherRel = vault.IsInside(other.Path) ? vault.ToRelative(other.Path) : other.Path;
                var marker = $"mindora-conflict:{other.Id}";
                if (text.Contains(marker)) continue;
                var link = vault.IsInside(other.Path) ? $"[[{otherRel.Replace(".md", "")}]]" : $"`{otherRel}`";
                var notice = $"\n\n> [!warning] Possibly conflicting information <!-- {marker} -->\n> Mindora found a near-duplicate source ({link}) whose facts differ from this note. " +
                             "The original text above is unchanged. Review both and keep the correct version.\n> Reason: " + c.Reason.Replace("\n", " ") + "\n";
                notices++;
                var r = writer.RequestChange(rel, text.TrimEnd() + notice, "Flag conflicting information", $"- Deduplication decision: {c.Reason}\n- Other source: {otherRel}", ChangeRisk.Substantial, "conflict-notice");
                Count(r, ref auto, ref proposed, ref refused);
            }
        }
        var summary = new RefinementSummary(reviewed, fixes, notices, auto, proposed, refused);
        store.Audit("refine.completed", onlyRelativePrefix ?? "vault", summary);
        return summary;
    }

    private static void Count(WriteResult r, ref int auto, ref int proposed, ref int refused)
    {
        switch (r.Outcome)
        {
            case "updated": auto++; break;
            case "proposed": proposed++; break;
            case "refused": refused++; break;
        }
    }

    private (HashSet<string> Exact, Dictionary<string, List<string>> Loose) BuildNameIndex()
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var loose = new Dictionary<string, List<string>>();
        foreach (var s in store.ListSources().Where(x => x.Kind is SourceKind.VaultNote or SourceKind.GeneratedNote && x.Path is not null && x.Status != SourceStatus.Missing))
        {
            var name = Path.GetFileNameWithoutExtension(s.Path!);
            var rel = vault.IsInside(s.Path!) ? vault.ToRelative(s.Path!)[..^3] : name;
            exact.Add(name);
            exact.Add(rel);
            if (!loose.TryGetValue(Key(name), out var l)) loose[Key(name)] = l = [];
            if (!l.Contains(name)) l.Add(name);
        }
        return (exact, loose);
    }

    private static string Key(string s) => Separators().Replace(s.ToLowerInvariant(), "");

    [GeneratedRegex(@"(?<!`)!?\[\[(?<t>[^\]|#\r\n]+)(?:#[^\]|\r\n]*)?(?:\|[^\]\r\n]*)?\]\]")]
    private static partial Regex WikiLink();

    [GeneratedRegex(@"[\s_\-.]+")]
    private static partial Regex Separators();
}
