using System.Text;
using System.Text.Json;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Quality;
using Mindora.Core.Text;
using Mindora.Infrastructure.Publishing;

namespace Mindora.Infrastructure.Quality;

public sealed record AuditedNote(string Path, NoteCategory Category, string Severity, int Words, bool Generated, string? Project, IReadOnlyList<NoteIssue> Issues, string Action);

public sealed record AuditLink(string From, string Target, bool Embed, bool FromGenerated, string? EmptyNote = null);

public sealed record AuditEdge(string From, string To, string Reason);

public sealed record VaultAuditReport(
    string Root,
    DateTime At,
    int MarkdownNotes,
    int FilesSeen,
    IReadOnlyList<string> NestedVaults,
    IReadOnlyList<AuditedNote> Notes,
    int ResolvedLinks,
    IReadOnlyList<AuditLink> BrokenLinks,
    IReadOnlyDictionary<string, int> GhostTargets,
    IReadOnlyList<string> Orphans,
    IReadOnlyList<AuditEdge> QuestionableLinks,
    IReadOnlyList<string> ProjectsWithoutRecord)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<IGrouping<NoteCategory, AuditedNote>> ByCategory => Notes.GroupBy(n => n.Category).OrderBy(g => g.Key);
    public int Count(NoteCategory c) => Notes.Count(n => n.Category == c);
}

/// <summary>
/// Read-only audit of every Markdown note in the vault: content quality (empty, title-only, empty headings, placeholder,
/// incomplete), structure (frontmatter, code fences), integrity of Mindora's own notes (source still present, citations,
/// quality gate), duplicates, outdated copies, link resolution with Obsidian's rules (broken links, ghost nodes, orphans)
/// and links that connect unrelated projects. Nothing in the vault is changed.
/// </summary>
public sealed class VaultAudit(MindoraOptions options)
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".obsidian", ".trash", "node_modules", "bin", "obj", ".vs", ".vscode", ".idea", ".venv", "venv", "dist", ".angular",
        "packages", "__pycache__", "TestResults", ".next", ".nuget"
    };

    private static readonly HashSet<string> OutdatedStatus = new(StringComparer.OrdinalIgnoreCase) { "superseded", "deprecated", "archived", "obsolete", "outdated" };

    public VaultAuditReport Run(string? root = null)
    {
        root = Path.GetFullPath(root ?? options.VaultPath).TrimEnd('\\', '/');
        var knowledge = options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/";
        var files = new List<string>();
        var nested = new List<string>();
        Walk(root, root, files, nested);

        var index = new LinkIndex(files);
        var mdFiles = files.Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var parsed = new Dictionary<string, (ObsidianNote Note, NoteAssessment A, string Prose)>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in mdFiles)
        {
            string text;
            try { text = File.ReadAllText(Path.Combine(root, rel)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var name = Path.GetFileNameWithoutExtension(rel);
            var note = ObsidianParser.Parse(text, name);
            parsed[rel] = (note, NoteQuality.Assess(text, name), NoteQuality.Meaningful(note.Body).Prose);
        }

        // Links, resolved the way Obsidian resolves them.
        var broken = new List<AuditLink>();
        var ghosts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var outEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var inEdges = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var questionable = new List<AuditEdge>();
        var resolvedCount = 0;
        foreach (var (rel, (note, _, _)) in parsed)
        {
            var generated = note.MindoraId is not null;
            var ownProject = generated ? note.Frontmatter.GetValueOrDefault("project")?.ToString() : ProjectRecords.ProjectOf(rel);
            var related = generated ? NoteQuality.Section(note.Body, "Related notes") ?? "" : "";
            foreach (var l in note.Links)
            {
                if (l.Target.Length == 0) continue; // [[#heading]] in the same note
                var target = index.Resolve(l.Target, rel);
                if (target is null)
                {
                    broken.Add(new(rel, l.Target, l.IsEmbed, generated));
                    if (!l.IsEmbed) ghosts[l.Target] = ghosts.GetValueOrDefault(l.Target) + 1;
                    continue;
                }
                if (target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && parsed.TryGetValue(target, out var tn) && tn.Note.MindoraId is null
                    && tn.A.Category is NoteCategory.Empty or NoteCategory.TitleOnly)
                {
                    // Resolves only to an empty note (typically created by Obsidian when this link was clicked): still a missing note.
                    broken.Add(new(rel, l.Target, l.IsEmbed, generated, target));
                    if (!l.IsEmbed) ghosts[l.Target] = ghosts.GetValueOrDefault(l.Target) + 1;
                    continue;
                }
                resolvedCount++;
                if (target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !target.Equals(rel, StringComparison.OrdinalIgnoreCase))
                {
                    if (!outEdges.TryGetValue(rel, out var set)) outEdges[rel] = set = new(StringComparer.OrdinalIgnoreCase);
                    if (set.Add(target)) inEdges[target] = inEdges.GetValueOrDefault(target) + 1;
                }
                if (generated && related.Contains(l.Raw, StringComparison.Ordinal))
                {
                    var targetProject = ProjectRecords.ProjectOf(target);
                    if (ProjectRecords.IsArchive(target)) questionable.Add(new(rel, target, "links a backup/superseded copy"));
                    else if (targetProject is not null && !string.Equals(targetProject, ownProject, StringComparison.OrdinalIgnoreCase))
                        questionable.Add(new(rel, target, ownProject is null ? $"links project {targetProject} from a note with no project" : $"links project {targetProject} from a {ownProject} note"));
                }
            }
        }

        var duplicateOf = FindDuplicates(parsed);
        // Two files carrying the same mindora_id are two copies of one knowledge record.
        foreach (var g in parsed.Where(p => p.Value.Note.MindoraId is not null).GroupBy(p => p.Value.Note.MindoraId!).Where(g => g.Count() > 1))
        {
            var keep = g.OrderByDescending(p => File.GetLastWriteTimeUtc(Path.Combine(root, p.Key))).First().Key;
            foreach (var other in g.Where(p => !p.Key.Equals(keep, StringComparison.OrdinalIgnoreCase))) duplicateOf[other.Key] = keep + " (same mindora_id; the most recently written copy is the live one)";
        }
        var results = new List<AuditedNote>();
        foreach (var (rel, (note, a, _)) in parsed.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var issues = a.Issues.ToList();
            var generated = note.MindoraId is not null;
            var category = a.Category;
            var severity = a.Severity;
            var project = generated ? note.Frontmatter.GetValueOrDefault("project")?.ToString() : ProjectRecords.ProjectOf(rel);
            void Raise(NoteCategory c, NoteIssue i)
            {
                issues.Add(i);
                if (category is NoteCategory.Healthy or NoteCategory.Index or NoteCategory.Incomplete or NoteCategory.Placeholder || Severity.Rank(i.Severity) > Severity.Rank(severity) && category is not (NoteCategory.Empty or NoteCategory.TitleOnly or NoteCategory.EmptyHeadings or NoteCategory.Malformed))
                {
                    category = c;
                    if (Severity.Rank(i.Severity) > Severity.Rank(severity) || severity == Core.Quality.Severity.Info) severity = i.Severity;
                }
            }

            var inKnowledge = rel.Replace('\\', '/').StartsWith(knowledge, StringComparison.OrdinalIgnoreCase);
            if (!generated && inKnowledge && category is NoteCategory.Empty or NoteCategory.TitleOnly)
                issues.Add(new("not-written-by-mindora", Core.Quality.Severity.High,
                    "In Mindora's knowledge folder but not written by Mindora (no mindora_id). Obsidian creates an empty note like this when an unresolved [[link]] or a grey graph node is clicked."));
            var nestedVault = nested.FirstOrDefault(v => rel.StartsWith(v + "/", StringComparison.OrdinalIgnoreCase));
            if (nestedVault is not null)
                issues.Add(new("inside-nested-vault", Core.Quality.Severity.Low, $"Inside a folder that was opened as a separate Obsidian vault ({nestedVault}); links from the main vault's paths do not resolve there."));

            if (generated)
            {
                // Short notes of certificates are not link indexes, and placeholder-like words quoted from a source are evidence.
                var gateOk = NoteQuality.ValidateGenerated(note.RawText, note.Frontmatter.GetValueOrDefault("mindora_kind")?.ToString() ?? "").Ok;
                if (category == NoteCategory.Index || category == NoteCategory.Placeholder && gateOk) { category = NoteCategory.Healthy; severity = Core.Quality.Severity.Info; issues.RemoveAll(i => i.Code == "placeholder"); }
                CheckGenerated(root, note, rel, Raise);
            }
            if (duplicateOf.TryGetValue(rel, out var canonical))
                Raise(NoteCategory.Duplicate, new("duplicate", ProjectRecords.IsArchive(rel) ? Core.Quality.Severity.Low : Core.Quality.Severity.Medium, $"Same content as {canonical}."));
            if (ProjectRecords.IsArchive(rel) || note.Frontmatter.GetValueOrDefault("status") is string st && OutdatedStatus.Contains(st))
                Raise(NoteCategory.Outdated, new("outdated", Core.Quality.Severity.Low, ProjectRecords.IsArchive(rel) ? "Backup, superseded or archive copy." : $"Frontmatter status is \"{note.Frontmatter["status"]}\"."));
            if (ProjectRecords.IsThirdParty(rel) && !inKnowledge)
            {
                category = NoteCategory.ThirdParty; severity = Core.Quality.Severity.Info;
                issues.Add(new("third-party", Core.Quality.Severity.Info, "Documentation of a third-party library inside a code folder."));
            }
            var brokenHere = broken.Where(b => b.From.Equals(rel, StringComparison.OrdinalIgnoreCase)).ToList();
            if (brokenHere.Count > 0)
                Raise(NoteCategory.NeedsReview, new("broken-links", generated ? Core.Quality.Severity.Medium : Core.Quality.Severity.Low,
                    $"{brokenHere.Count} link(s) do not resolve to a real note: " + string.Join(", ", brokenHere.Take(4).Select(b => (b.Embed ? "![[" : "[[") + b.Target + "]]" + (b.EmptyNote is null ? "" : " (only an empty note)"))) + (brokenHere.Count > 4 ? ", …" : "")));
            var odd = questionable.Where(q => q.From.Equals(rel, StringComparison.OrdinalIgnoreCase)).ToList();
            if (odd.Count > 0)
                Raise(NoteCategory.NeedsReview, new("unrelated-links", Core.Quality.Severity.Medium, $"{odd.Count} \"Related notes\" link(s) point to other projects or backup copies."));

            results.Add(new(rel, category, severity, a.Words, generated, project, issues, ActionFor(category, generated, issues)));
        }

        var orphans = parsed.Keys.Where(r => !outEdges.ContainsKey(r) && !inEdges.ContainsKey(r)
                                             && parsed[r].Note.Links.Count == 0 && !ProjectRecords.IsArchive(r)).OrderBy(r => r).ToList();
        var projectsDir = Path.Combine(root, "Projects");
        var records = new ProjectRecords(new Vault.VaultPaths(new MindoraOptions { VaultPath = root }));
        var noRecord = Directory.Exists(projectsDir)
            ? Directory.EnumerateDirectories(projectsDir).Select(Path.GetFileName).Where(p => p is not null && records.CanonicalNote(p) is null).Cast<string>().OrderBy(p => p).ToList()
            : [];
        return new(root, DateTime.Now, parsed.Count, files.Count, nested, results, resolvedCount, broken,
            ghosts.OrderByDescending(g => g.Value).ThenBy(g => g.Key).ToDictionary(g => g.Key, g => g.Value), orphans, questionable, noRecord);
    }

    private static void CheckGenerated(string root, ObsidianNote note, string rel, Action<NoteCategory, NoteIssue> raise)
    {
        var kind = note.Frontmatter.GetValueOrDefault("mindora_kind")?.ToString() ?? "";
        if (kind is "proposal" or "learning-history") return;
        var source = note.Frontmatter.GetValueOrDefault("source")?.ToString();
        if (source is not null && (source.Contains('/') || Path.HasExtension(source)) && !File.Exists(Path.Combine(root, source.Replace('/', Path.DirectorySeparatorChar))))
            raise(NoteCategory.Unsupported, new("source-missing", Core.Quality.Severity.High, $"Its source `{source}` is no longer in the vault; the note is unsupported."));
        var gate = NoteQuality.ValidateGenerated(note.RawText, kind);
        if (!gate.Ok)
        {
            var citation = gate.Problems.Any(p => p.Contains("citation"));
            raise(citation ? NoteCategory.Unsupported : NoteCategory.NeedsReview,
                new("quality-gate", Core.Quality.Severity.Medium, "Fails Mindora's publish check: " + gate.Summary + "."));
        }
    }

    private static Dictionary<string, string> FindDuplicates(Dictionary<string, (ObsidianNote Note, NoteAssessment A, string Prose)> parsed)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidates = parsed.Where(p => p.Value.A.Words >= 80)
            .Select(p => (Rel: p.Key, p.Value.A.Words, Fp: Fingerprints.ContentFingerprint(p.Value.Prose), Sim: Fingerprints.SimHash(p.Value.Prose)))
            .OrderBy(c => ProjectRecords.IsArchive(c.Rel)).ThenBy(c => c.Rel.Length).ThenBy(c => c.Rel, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (result.ContainsKey(candidates[i].Rel)) continue;
            for (var j = i + 1; j < candidates.Count; j++)
            {
                var (a, b) = (candidates[i], candidates[j]);
                if (result.ContainsKey(b.Rel)) continue;
                var ratio = Math.Min(a.Words, b.Words) / (double)Math.Max(a.Words, b.Words);
                if (a.Fp == b.Fp || ratio >= 0.85 && Fingerprints.HammingDistance(a.Sim, b.Sim) <= 3)
                    result[b.Rel] = a.Rel;
            }
        }
        return result;
    }

    private static string ActionFor(NoteCategory c, bool generated, List<NoteIssue> issues)
    {
        if (issues.Any(i => i.Code == "not-written-by-mindora"))
            return "Delete it (after checking nothing you wrote is in it), or write the note. Open C:\\portfolio itself as the Obsidian vault so Mindora's links resolve.";
        return c switch
        {
            NoteCategory.Empty => "Write the note or delete it. Mindora never deletes it for you.",
            NoteCategory.TitleOnly => "Add the content from the project's sources, or delete it if it was created by accident.",
            NoteCategory.EmptyHeadings => "Fill in the sections from the sources, or remove the empty headings.",
            NoteCategory.Placeholder => "Replace the placeholder text with real content, or delete the note.",
            NoteCategory.Incomplete => "Complete the empty sections or the very short body.",
            NoteCategory.Duplicate => "Keep the copy named in the issue; archive or delete this one.",
            NoteCategory.Malformed => "Fix the frontmatter or the unclosed code block so Obsidian can read it.",
            NoteCategory.Unsupported => generated ? "Run `mindora repair-knowledge`: the note is republished from its source, or marked for review if the source is gone." : "Add the source of these statements.",
            NoteCategory.Outdated => "Backup or superseded copy: it is left out of Mindora's related links. Keep or archive it.",
            NoteCategory.ThirdParty => "Not your knowledge: exclude these library folders from Mindora (add the folder name to Vault.ExcludedDirectoryNames) so they stay out of search.",
            NoteCategory.NeedsReview => generated ? "Run `mindora repair-knowledge` to republish it with the fixed links; then review what is left." : "Fix the links listed, or create the notes they point to.",
            _ => "None."
        };
    }

    private static void Walk(string root, string dir, List<string> files, List<string> nested)
    {
        IEnumerable<string> subdirs, here;
        try { subdirs = Directory.EnumerateDirectories(dir).ToList(); here = Directory.EnumerateFiles(dir).ToList(); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }
        foreach (var f in here)
            if (!Path.GetFileName(f).StartsWith("vault-audit-", StringComparison.OrdinalIgnoreCase)) // the audit's own reports
                files.Add(Path.GetRelativePath(root, f).Replace('\\', '/'));
        foreach (var sd in subdirs)
        {
            var name = Path.GetFileName(sd);
            if (name.Equals(".obsidian", StringComparison.OrdinalIgnoreCase) && !dir.Equals(root, StringComparison.OrdinalIgnoreCase))
                nested.Add(Path.GetRelativePath(root, dir).Replace('\\', '/'));
            if (SkipDirs.Contains(name)) continue;
            try { if (new DirectoryInfo(sd).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
            Walk(root, sd, files, nested);
        }
    }

    // ------------------------------------------------------------------ reports
    public static string ToMarkdown(VaultAuditReport r)
    {
        var sb = new StringBuilder();
        sb.Append($"# Vault audit: {r.Root}\n\n");
        sb.Append($"Run {r.At:yyyy-MM-dd HH:mm} by `mindora audit-vault` (read-only: no note was changed).\n\n");
        sb.Append($"- Markdown notes audited: **{r.MarkdownNotes}** (of {r.FilesSeen} files seen; .git, .obsidian, node_modules, bin, obj and similar tool folders are skipped)\n");
        sb.Append($"- Mindora-generated notes: {r.Notes.Count(n => n.Generated)}\n");
        sb.Append($"- Links that resolve: {r.ResolvedLinks}; links that do not: {r.BrokenLinks.Count} ({r.GhostTargets.Count} distinct missing targets, shown as grey nodes in the graph)\n");
        sb.Append($"- Notes with no links in or out: {r.Orphans.Count}\n\n");
        if (r.NestedVaults.Count > 0)
        {
            sb.Append("> [!warning] Separate vaults inside this vault\n");
            foreach (var v in r.NestedVaults) sb.Append($"> - `{v}` has its own `.obsidian` folder.\n");
            sb.Append("> Opened on its own, links written for the main vault (paths from its top) do not resolve, and clicking them creates empty notes. Open the top folder as the vault.\n\n");
        }

        sb.Append("## Summary by category\n\n| Category | Notes | Of which Mindora-generated |\n|---|---:|---:|\n");
        foreach (var g in r.ByCategory) sb.Append($"| {NoteQuality.Describe(g.Key)} | {g.Count()} | {g.Count(n => n.Generated)} |\n");
        sb.Append('\n');

        foreach (var g in r.ByCategory.Where(g => g.Key is not (NoteCategory.Healthy or NoteCategory.Index)))
        {
            sb.Append($"## {Cap(NoteQuality.Describe(g.Key))} ({g.Count()})\n\n| Note | Severity | Words | Issues | Recommended action |\n|---|---|---:|---|---|\n");
            foreach (var n in g.OrderByDescending(n => Severity.Rank(n.Severity)).ThenBy(n => n.Path))
                sb.Append($"| `{n.Path}`{(n.Generated ? " (Mindora)" : "")} | {n.Severity} | {n.Words} | {Esc(string.Join(" ", n.Issues.Select(i => i.Message)))} | {Esc(n.Action)} |\n");
            sb.Append('\n');
        }

        var healthyWithIssues = r.Notes.Where(n => n.Category is NoteCategory.Healthy or NoteCategory.Index && n.Issues.Count > 0).ToList();
        if (healthyWithIssues.Count > 0)
        {
            sb.Append($"## Healthy notes with minor issues ({healthyWithIssues.Count})\n\n| Note | Issues |\n|---|---|\n");
            foreach (var n in healthyWithIssues) sb.Append($"| `{n.Path}` | {Esc(string.Join(" ", n.Issues.Select(i => i.Message)))} |\n");
            sb.Append('\n');
        }

        sb.Append("## Links and graph\n\n");
        sb.Append($"### Missing link targets ({r.GhostTargets.Count})\n\nEach is a grey node in Obsidian's graph. Clicking one creates an empty note with that name.\n\n| Target | Links to it |\n|---|---:|\n");
        foreach (var (t, c) in r.GhostTargets.Take(200)) sb.Append($"| `[[{Esc(t)}]]` | {c} |\n");
        if (r.GhostTargets.Count > 200) sb.Append($"| … {r.GhostTargets.Count - 200} more (see the JSON report) | |\n");
        sb.Append('\n');
        sb.Append($"### Links between unrelated notes ({r.QuestionableLinks.Count})\n\n");
        if (r.QuestionableLinks.Count == 0) sb.Append("None.\n\n");
        else
        {
            sb.Append("\"Related notes\" written by Mindora that point to another project or to a backup copy.\n\n| From | To | Why it is questionable |\n|---|---|---|\n");
            foreach (var q in r.QuestionableLinks) sb.Append($"| `{q.From}` | `{q.To}` | {q.Reason} |\n");
            sb.Append('\n');
        }
        sb.Append($"### Projects without a project note ({r.ProjectsWithoutRecord.Count})\n\nFolders under Projects/ with no README, index or note named after the project. Mindora names them as plain text instead of linking to a note that does not exist.\n\n");
        foreach (var p in r.ProjectsWithoutRecord) sb.Append($"- {p}\n");
        sb.Append($"\n### Notes with no links in or out ({r.Orphans.Count})\n\nNot a defect on its own; listed so you can connect notes that belong together.\n\n");
        foreach (var o in r.Orphans.Take(150)) sb.Append($"- `{o}`\n");
        if (r.Orphans.Count > 150) sb.Append($"- … {r.Orphans.Count - 150} more (see the JSON report)\n");
        return sb.ToString();
    }

    public static string ToJson(VaultAuditReport r) => JsonSerializer.Serialize(r, new JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    });

    // Link text in the report is escaped so the report itself adds no links (or grey nodes) to your graph.
    private static string Esc(string s) => s.Replace("|", "\\|").Replace("\n", " ").Replace("[[", "\\[\\[").Replace("]]", "\\]\\]");
    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Resolves wikilink targets the way Obsidian does: exact path, path suffix, then file name; .md implied.</summary>
    private sealed class LinkIndex
    {
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _noExt = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _byName = new(StringComparer.OrdinalIgnoreCase);

        public LinkIndex(IEnumerable<string> files)
        {
            foreach (var f in files)
            {
                _paths.Add(f);
                var isMd = f.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
                if (isMd) _noExt.TryAdd(f[..^3], f);
                var name = isMd ? Path.GetFileNameWithoutExtension(f) : Path.GetFileName(f);
                if (!_byName.TryGetValue(name, out var l)) _byName[name] = l = [];
                l.Add(f);
                if (isMd)
                {
                    if (!_byName.TryGetValue(Path.GetFileName(f), out var l2)) _byName[Path.GetFileName(f)] = l2 = [];
                    l2.Add(f);
                }
            }
        }

        public string? Resolve(string target, string fromRel)
        {
            var t = target.Replace('\\', '/').Trim().TrimStart('/');
            if (t.Length == 0) return fromRel;
            if (t.StartsWith("./") || t.StartsWith("../"))
            {
                var dir = Path.GetDirectoryName(fromRel)?.Replace('\\', '/') ?? "";
                var combined = Path.GetFullPath(Path.Combine("C:/v", dir, t)).Replace('\\', '/');
                t = combined.StartsWith("C:/v/", StringComparison.OrdinalIgnoreCase) ? combined[5..] : t;
            }
            if (_paths.Contains(t)) return t;
            if (_noExt.TryGetValue(t, out var md)) return md;
            if (t.Contains('/'))
            {
                var suffix = "/" + t;
                return _paths.FirstOrDefault(p => p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                       ?? _noExt.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).Select(k => _noExt[k]).FirstOrDefault();
            }
            return _byName.TryGetValue(t, out var byName) ? byName[0] : null;
        }
    }
}
