using Mindora.Core.Options;

namespace Mindora.Infrastructure.Vault;

/// <summary>Path safety for the vault: every write target is resolved and verified to stay inside the vault root.</summary>
public sealed class VaultPaths(MindoraOptions options)
{
    public string Root { get; } = Path.GetFullPath(options.VaultPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public bool IsInside(string fullPath)
    {
        var p = Path.GetFullPath(fullPath);
        return p.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves a vault-relative path. Throws on traversal outside the vault, rooted paths, ADS or device names.</summary>
    public string Resolve(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new UnauthorizedAccessException("Empty vault path.");
        if (Path.IsPathRooted(relative) || relative.StartsWith('\\') || relative.StartsWith('/'))
            throw new UnauthorizedAccessException($"Absolute paths are not accepted as vault-relative paths: '{relative}'.");
        if (relative.Contains(':')) throw new UnauthorizedAccessException($"Invalid character ':' in vault path '{relative}'.");
        foreach (var part in relative.Split('/', '\\'))
        {
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "COM1" or "COM2" or "COM3" or "LPT1" or "LPT2")
                throw new UnauthorizedAccessException($"Reserved device name in vault path '{relative}'.");
        }
        var full = Path.GetFullPath(Path.Combine(Root, relative));
        if (!IsInside(full)) throw new UnauthorizedAccessException($"Path '{relative}' escapes the vault root.");
        return full;
    }

    public string ToRelative(string fullPath) => Path.GetRelativePath(Root, Path.GetFullPath(fullPath)).Replace('\\', '/');

    public static string Identity(string relativeOrFull) => "file:" + relativeOrFull.Replace('\\', '/').ToLowerInvariant();
}
