using System.IO.Compression;
using System.Text.Json;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Operations;

public sealed record BackupManifest(string CreatedAt, string AppVersion, int SchemaVersion, Dictionary<string, string> Sha256, string Note);

/// <summary>
/// Backup/restore of SQLite (consistent online copy), configuration and secrets. Vector indexes are rebuilt from the
/// embedding cache stored inside SQLite, so no model call is needed after restore. Generated Markdown notes live in the
/// vault (covered by the user's own vault backup/git); their metadata and revision history are inside SQLite.
/// </summary>
public sealed class BackupService(MindoraOptions options, Db db, Store store)
{
    public string CreateBackup(string? destinationDir = null)
    {
        var dir = destinationDir ?? options.BackupsPath;
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var work = Path.Combine(options.TempPath, "backup-" + stamp);
        Directory.CreateDirectory(work);
        try
        {
            var files = new Dictionary<string, string>();
            var dbCopy = Path.Combine(work, "mindora.db");
            db.BackupTo(dbCopy);
            files["mindora.db"] = dbCopy;
            var cfg = Path.Combine(options.DataPath, "config.json");
            if (File.Exists(cfg)) files["config.json"] = cfg;
            if (Directory.Exists(options.SecretsPath))
                foreach (var s in Directory.GetFiles(options.SecretsPath, "*.dpapi"))
                    files["secrets/" + Path.GetFileName(s)] = s;

            var hashes = files.ToDictionary(kv => kv.Key, kv => Fingerprints.Sha256File(kv.Value));
            int schema;
            using (var c = db.Open()) schema = Db.Scalar<int>(c, "SELECT MAX(version) FROM schema_migrations");
            var manifest = new BackupManifest(DateTime.UtcNow.ToString("o"), typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "1.0.0", schema, hashes,
                "Secrets are DPAPI-protected for the current Windows user; restore on another account requires re-pairing the browser extension.");
            var zipPath = Path.Combine(dir, $"mindora-backup-{stamp}.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var (name, path) in files) zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                var m = zip.CreateEntry("manifest.json");
                using var w = new StreamWriter(m.Open());
                w.Write(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            }
            store.Audit("backup.created", zipPath, new { files = hashes.Keys });
            PruneOld(dir);
            return zipPath;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* best effort */ }
        }
    }

    /// <summary>Verifies a backup archive: manifest present, every hash matches, database passes integrity_check.</summary>
    public (bool Ok, string Message) Verify(string zipPath)
    {
        var work = Path.Combine(options.TempPath, "verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = Extract(zipPath, work);
            var integrity = new Db(Path.Combine(work, "mindora.db")).IntegrityCheck();
            return integrity == "ok" ? (true, $"Backup OK: {manifest.Sha256.Count} file(s), schema {manifest.SchemaVersion}, created {manifest.CreatedAt}.") : (false, "Database integrity check failed: " + integrity);
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>Restores database, config and secrets. The current state is backed up first (pre-restore safety copy).</summary>
    public string Restore(string zipPath)
    {
        var (ok, msg) = Verify(zipPath);
        if (!ok) throw new InvalidOperationException("Refusing to restore an invalid backup: " + msg);
        var safety = File.Exists(options.DatabasePath) ? CreateBackup(Path.Combine(options.BackupsPath, "pre-restore")) : null;
        var work = Path.Combine(options.TempPath, "restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            Extract(zipPath, work);
            // Replace DB via the backup API so open WAL state is handled correctly.
            var restored = new Db(Path.Combine(work, "mindora.db"));
            restored.BackupTo(options.DatabasePath + ".restoring");
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(options.DatabasePath + suffix)) File.Delete(options.DatabasePath + suffix);
            File.Move(options.DatabasePath + ".restoring", options.DatabasePath);
            var cfg = Path.Combine(work, "config.json");
            if (File.Exists(cfg)) File.Copy(cfg, Path.Combine(options.DataPath, "config.json"), true);
            var secrets = Path.Combine(work, "secrets");
            if (Directory.Exists(secrets))
            {
                Directory.CreateDirectory(options.SecretsPath);
                foreach (var f in Directory.GetFiles(secrets)) File.Copy(f, Path.Combine(options.SecretsPath, Path.GetFileName(f)), true);
            }
            var newDb = new Db(options.DatabasePath);
            newDb.Migrate();
            var s = new Store(newDb);
            s.ClearVectorSync(); // vectors are rebuilt from the embedding cache on the next index run
            s.Audit("backup.restored", zipPath, new { safety_copy = safety });
            return safety is null ? "Restored." : $"Restored. Previous state saved to {safety}.";
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    private static BackupManifest Extract(string zipPath, string work)
    {
        Directory.CreateDirectory(work);
        using var zip = ZipFile.OpenRead(zipPath);
        var m = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("Backup has no manifest.json.");
        BackupManifest manifest;
        using (var s = m.Open()) manifest = JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new InvalidDataException("Unreadable manifest.");
        foreach (var (name, hash) in manifest.Sha256)
        {
            if (name.Contains("..") || Path.IsPathRooted(name)) throw new InvalidDataException($"Unsafe entry name '{name}'.");
            var e = zip.GetEntry(name) ?? throw new InvalidDataException($"Backup is missing '{name}'.");
            var dest = Path.GetFullPath(Path.Combine(work, name));
            if (!dest.StartsWith(Path.GetFullPath(work) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Zip slip detected.");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, true);
            if (Fingerprints.Sha256File(dest) != hash) throw new InvalidDataException($"Checksum mismatch for '{name}'.");
        }
        return manifest;
    }

    private void PruneOld(string dir)
    {
        var old = Directory.GetFiles(dir, "mindora-backup-*.zip").OrderByDescending(f => f).Skip(Math.Max(1, options.Storage.BackupRetentionCount));
        foreach (var f in old) { try { File.Delete(f); } catch { } }
    }
}
