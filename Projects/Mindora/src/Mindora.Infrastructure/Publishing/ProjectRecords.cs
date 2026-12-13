using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

/// <summary>
/// Finds the canonical record of a project: the note you keep at the top of its folder (README, a note named after the
/// project, index or overview). Mindora links its notes to that record instead of to a bare [[Project]] name, which in
/// Obsidian is an unresolved link (a grey graph node that creates an empty note when clicked). Mindora does not create a
/// parallel project note when you already have one.
/// </summary>
public sealed class ProjectRecords(VaultPaths vault)
{
    private static readonly string[] Candidates = ["README.md", "{0}.md", "index.md", "overview.md", "Overview.md"];

    /// <summary>Vault-relative path (without .md) of the project's own note, or null when the project has none.</summary>
    public string? CanonicalNote(string project)
    {
        var dir = Path.Combine(vault.Root, "Projects", project);
        if (!Directory.Exists(dir)) return null;
        foreach (var c in Candidates)
        {
            var name = string.Format(c, project);
            var full = Path.Combine(dir, name);
            if (File.Exists(full) && new FileInfo(full).Length > 0) return vault.ToRelative(full)[..^3];
        }
        // README-PERSONAL.md, Readme.md and similar.
        var readme = Directory.EnumerateFiles(dir, "README*.md").Where(f => new FileInfo(f).Length > 0).OrderBy(f => f.Length).FirstOrDefault();
        return readme is null ? null : vault.ToRelative(readme)[..^3];
    }

    /// <summary>
    /// The "Project:" line of a generated note: a link that resolves to the project's own note, or the project name as
    /// plain text (with its folder) when the project has no note. Never a link to a note that does not exist.
    /// </summary>
    public string ProjectLine(string project)
    {
        var note = CanonicalNote(project);
        return note is not null
            ? $"Project: [[{note}|{project}]]"
            : $"Project: {project} (folder `Projects/{project}`; it has no README or project note yet)";
    }

    /// <summary>The project a vault-relative path belongs to (Projects/&lt;name&gt;/...), or null.</summary>
    public static string? ProjectOf(string? vaultRelativePath)
    {
        if (vaultRelativePath is null) return null;
        var parts = vaultRelativePath.Replace('\\', '/').Split('/');
        return parts.Length >= 3 && parts[0].Equals("Projects", StringComparison.OrdinalIgnoreCase) ? parts[1] : null;
    }

    private static readonly HashSet<string> ThirdPartyDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "plugins", "vendor", "vendors", "third_party", "third-party", "thirdparty", "bower_components", "fonts", "jspm_packages", "Pods"
    };

    /// <summary>Documentation of third-party libraries copied into a code folder (jQuery plugins, fonts, vendor packages): not your knowledge.</summary>
    public static bool IsThirdParty(string vaultRelativePath) =>
        vaultRelativePath.Replace('\\', '/').Split('/').SkipLast(1).Any(ThirdPartyDirs.Contains);

    /// <summary>Backup, superseded and archive copies: never offered as related knowledge.</summary>
    public static bool IsArchive(string vaultRelativePath) =>
        vaultRelativePath.Replace('\\', '/').Split('/').SkipLast(1).Any(s =>
            s.Equals("_bk", StringComparison.OrdinalIgnoreCase) || s.Equals("superseded", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("archive", StringComparison.OrdinalIgnoreCase) || s.Equals("_archive", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("deprecated", StringComparison.OrdinalIgnoreCase) || s.StartsWith(".", StringComparison.Ordinal));
}
