using Mindora.Core.Options;

namespace Mindora.Infrastructure.Vault;

public sealed record DiscoveredFile(string FullPath, string RelativePath, long Size, DateTime ModifiedUtc);

public sealed record VaultConventions(
    IReadOnlyList<string> TopLevelFolders,
    IReadOnlyDictionary<string, int> FrontmatterKeys,
    IReadOnlyDictionary<string, int> Tags,
    int NotesWithFrontmatter,
    int NotesWithWikiLinks,
    int TotalNotes,
    string NamingStyle);

/// <summary>Recursively discovers eligible files, honouring directory-name and relative-path exclusions.</summary>
public sealed class VaultScanner(MindoraOptions options)
{
    private readonly HashSet<string> _excludedNames = new(options.Vault.ExcludedDirectoryNames.Where(n => !n.Contains('\\')), StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _excludedRel = options.Vault.ExcludedRelativePaths
        .Concat(options.Vault.ExcludedDirectoryNames.Where(n => n.Contains('\\')))
        .Append(options.Publishing.ProposalsFolder) // proposals are review copies, never knowledge
        .Select(p => p.Replace('\\', '/').Trim('/').ToLowerInvariant()).ToList();

    public bool IsExcluded(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').Trim('/').ToLowerInvariant();
        var parts = rel.Split('/');
        if (parts.Take(parts.Length - 1).Any(p => _excludedNames.Contains(p))) return true;
        if (options.Vault.ExcludeThirdPartyDocs && Publishing.ProjectRecords.IsThirdParty(rel)) return true;
        if (!options.Vault.IndexEvaluationArtifacts && EvaluationArtifacts.Classify(rel) is not null) return true;
        return _excludedRel.Any(x => rel == x || rel.StartsWith(x + "/") || ("/" + rel + "/").Contains("/" + x + "/"));
    }

    /// <summary>Enumerates files under root with the given extensions. Never follows reparse points (junctions/symlinks).</summary>
    public IEnumerable<DiscoveredFile> Discover(string root, IReadOnlyCollection<string> extensions, CancellationToken ct = default)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root)) yield break;
        var exts = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<string> subdirs, files;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir).ToList();
                files = Directory.EnumerateFiles(dir).ToList();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                continue;
            }
            foreach (var sd in subdirs)
            {
                var rel = Path.GetRelativePath(root, sd);
                if (IsExcluded(rel + "/x")) continue;
                try
                {
                    if (new DirectoryInfo(sd).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                }
                catch { continue; }
                stack.Push(sd);
            }
            foreach (var f in files)
            {
                if (!exts.Contains(Path.GetExtension(f))) continue;
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                if (IsExcluded(rel)) continue;
                FileInfo fi;
                try { fi = new FileInfo(f); } catch { continue; }
                yield return new DiscoveredFile(fi.FullName, rel, fi.Length, fi.LastWriteTimeUtc);
            }
        }
    }

    /// <summary>Learns the vault's existing conventions (folders, frontmatter keys, tags, naming) so publishing can follow them.</summary>
    public VaultConventions DiscoverConventions(string root, int sample = 2000)
    {
        var top = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(Path.GetFileName).Where(n => n is not null && !_excludedNames.Contains(n) && !n.StartsWith('.')).Cast<string>().OrderBy(x => x).ToList()
            : [];
        var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int withFm = 0, withLinks = 0, total = 0, kebab = 0, spaced = 0, snake = 0;
        foreach (var f in Discover(root, options.Vault.NoteExtensions).Take(sample))
        {
            total++;
            string text;
            try { text = File.ReadAllText(f.FullPath); } catch { continue; }
            var note = Core.Obsidian.ObsidianParser.Parse(text, Path.GetFileNameWithoutExtension(f.FullPath));
            if (note.FrontmatterBlock.Length > 0) withFm++;
            if (note.Links.Count > 0) withLinks++;
            foreach (var k in note.Frontmatter.Keys) keys[k] = keys.GetValueOrDefault(k) + 1;
            foreach (var t in note.Tags) tags[t] = tags.GetValueOrDefault(t) + 1;
            var name = Path.GetFileNameWithoutExtension(f.FullPath);
            if (name.Contains(' ')) spaced++;
            else if (name.Contains('-')) kebab++;
            else if (name.Contains('_')) snake++;
        }
        var style = spaced >= kebab && spaced >= snake ? "Title Case With Spaces" : kebab >= snake ? "kebab-case" : "snake_case";
        return new VaultConventions(top, keys, tags, withFm, withLinks, total, style);
    }
}
