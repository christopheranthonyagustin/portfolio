using System.Security.Cryptography;
using System.Text;

namespace Mindora.Infrastructure.Operations;

/// <summary>Secrets stored with Windows DPAPI (CurrentUser scope): unreadable by other users or on other machines.</summary>
public sealed class SecretStore(string directory)
{
    private static readonly byte[] Entropy = "Mindora.Personal.v1"u8.ToArray();

    public string GetOrCreate(string name, Func<string> factory)
    {
        var existing = Get(name);
        if (existing is not null) return existing;
        var value = factory();
        Set(name, value);
        return value;
    }

    public string? Get(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Set(string name, string value)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(PathFor(name), ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
    }

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string PathFor(string name)
    {
        if (name.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_')) throw new ArgumentException("Invalid secret name.");
        return Path.Combine(directory, name + ".dpapi");
    }
}
