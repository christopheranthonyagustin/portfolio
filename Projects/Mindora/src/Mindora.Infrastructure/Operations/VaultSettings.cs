using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Operations;

/// <summary>Result of checking a folder as an Obsidian vault. Only reads: nothing in the folder is created or changed.</summary>
public sealed record VaultCheck
{
    public string Path { get; init; } = "";
    public bool Ok { get; init; }
    public bool Exists { get; init; }
    public bool Readable { get; init; }
    /// <summary>The folder has a .obsidian settings folder (opened in Obsidian at least once).</summary>
    public bool ObsidianFolder { get; init; }
    public int MarkdownFiles { get; init; }
    /// <summary>Counting stopped early (very large folder); <see cref="MarkdownFiles"/> is a lower bound.</summary>
    public bool CountIncomplete { get; init; }
    public List<string> Problems { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

/// <summary>What the browser extension shows about the vault: the folder the running worker uses and the configured one.</summary>
public sealed record VaultStatus
{
    public required VaultCheck Active { get; init; }
    /// <summary>VaultPath in config.json (what the worker uses after its next start).</summary>
    public string? ConfiguredPath { get; init; }
    /// <summary>config.json names another folder than the running worker uses: restart Mindora to switch.</summary>
    public bool RestartRequired { get; init; }
    /// <summary>Set when an environment variable overrides config.json (changes made here then have no effect).</summary>
    public string? EnvironmentOverride { get; init; }
    public bool PublishingEnabled { get; init; }
    public string KnowledgeFolder { get; init; } = "";
    public long IndexedSources { get; init; }
}

/// <summary>
/// Reads and changes the vault location for the browser extension, through the authenticated loopback receiver.
/// The extension never touches the file system: it asks the running Mindora worker, which checks the folder
/// (read-only), and on request writes the new location to config.json (keeping a .bak copy). The vault itself is
/// never written by this class. The new location is used after Mindora restarts.
/// </summary>
public sealed class VaultSettings(MindoraOptions options, Store store)
{
    public const string EnvironmentVariable = "MINDORA__VaultPath";
    private const int MaxCount = 200_000;
    private static readonly TimeSpan CountBudget = TimeSpan.FromSeconds(3);

    public string ConfigPath => System.IO.Path.Combine(options.DataPath, "config.json");

    public VaultStatus Status() => new()
    {
        Active = Inspect(options.VaultPath, options.DataPath),
        ConfiguredPath = ReadConfiguredPath(),
        RestartRequired = ReadConfiguredPath() is { } c && !SamePath(c, options.VaultPath),
        EnvironmentOverride = Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } ? EnvironmentVariable : null,
        PublishingEnabled = options.Publishing.Enabled,
        KnowledgeFolder = options.Publishing.KnowledgeFolder,
        IndexedSources = store.Count("SELECT COUNT(*) FROM sources")
    };

    public VaultCheck Check(string? path) => Inspect(path, options.DataPath);

    /// <summary>Checks the folder and, when it is a usable vault, records it as VaultPath in config.json.</summary>
    public (VaultCheck Check, bool Saved, bool RestartRequired, string? Backup) Configure(string? path)
    {
        var check = Inspect(path, options.DataPath);
        if (!check.Ok) return (check, false, false, null);
        var root = File.Exists(ConfigPath)
            ? JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new InvalidDataException("config.json is not a JSON object.")
            : new JsonObject();
        if (root["Mindora"] is not JsonObject m) { m = new JsonObject(); root["Mindora"] = m; }
        string? backup = null;
        if (File.Exists(ConfigPath))
        {
            backup = ConfigPath + ".bak";
            File.Copy(ConfigPath, backup, overwrite: true);
        }
        m["VaultPath"] = check.Path;
        Directory.CreateDirectory(options.DataPath);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new System.Text.UTF8Encoding(false));
        File.Move(tmp, ConfigPath, overwrite: true);
        var restart = !SamePath(check.Path, options.VaultPath);
        store.Audit("vault.configured", check.Path, new { previous = options.VaultPath, restartRequired = restart, via = "receiver" });
        return (check, true, restart, backup);
    }

    public string? ReadConfiguredPath()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return null;
            var root = JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return root?["Mindora"]?["VaultPath"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string p)
    {
        try { return System.IO.Path.GetFullPath(p).TrimEnd('\\', '/'); }
        catch { return p.Trim(); }
    }

    /// <summary>Checks a folder as a vault without writing anything. Refuses relative, network, drive-root and system folders.</summary>
    public static VaultCheck Inspect(string? rawPath, string dataPath)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var path = (rawPath ?? "").Trim().Trim('"', '\'').Trim();
        if (path.Length == 0) return new VaultCheck { Problems = ["No folder was given."] };
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return new VaultCheck { Path = path, Problems = ["Network paths are not supported: use a folder on this computer, for example C:\\portfolio."] };
        if (!System.IO.Path.IsPathFullyQualified(path))
            return new VaultCheck { Path = path, Problems = ["Give the full path of the vault folder, for example C:\\portfolio."] };
        string full;
        try { full = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new VaultCheck { Path = path, Problems = ["That is not a valid folder path."] };
        }
        if (full.Length <= 3) problems.Add("A whole drive cannot be the vault: choose the vault folder itself.");
        foreach (var sys in SystemFolders())
            if (IsSameOrInside(full, sys)) { problems.Add("System folders cannot be used as a vault."); break; }
        if (dataPath.Length > 0 && IsSameOrInside(full, dataPath))
            problems.Add("This is Mindora's own data folder, not an Obsidian vault.");

        var exists = Directory.Exists(full);
        if (!exists)
        {
            problems.Add(File.Exists(full) ? "This is a file, not a folder." : "The folder does not exist or cannot be reached (is the drive connected?).");
            return new VaultCheck { Path = full, Exists = false, Problems = problems };
        }

        var readable = true;
        try { using var e = Directory.EnumerateFileSystemEntries(full).GetEnumerator(); e.MoveNext(); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            readable = false;
            problems.Add("Mindora is not allowed to read this folder (Windows permissions).");
        }

        var obsidian = readable && Directory.Exists(System.IO.Path.Combine(full, ".obsidian"));
        var count = 0;
        var incomplete = false;
        if (readable && problems.Count == 0)
        {
            var sw = Stopwatch.StartNew();
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
            foreach (var _ in Directory.EnumerateFiles(full, "*.md", opts))
            {
                if (++count >= MaxCount || sw.Elapsed > CountBudget) { incomplete = true; break; }
            }
            if (!obsidian && count == 0)
                problems.Add("This does not look like an Obsidian vault: it has no .obsidian folder and no Markdown notes.");
            else if (!obsidian)
                warnings.Add("No .obsidian folder: the folder has Markdown notes but has not been opened as a vault in Obsidian. Mindora can still read it.");
        }
        return new VaultCheck
        {
            Path = full, Exists = true, Readable = readable, ObsidianFolder = obsidian, MarkdownFiles = count, CountIncomplete = incomplete,
            Problems = problems, Warnings = warnings, Ok = problems.Count == 0
        };
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        var p = Normalize(path) + "\\";
        var f = Normalize(folder) + "\\";
        return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SystemFolders() =>
        new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        }.Where(s => !string.IsNullOrEmpty(s));
}
