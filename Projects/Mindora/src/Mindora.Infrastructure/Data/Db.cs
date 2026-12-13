using System.Globalization;
using Microsoft.Data.Sqlite;
using Mindora.Core.Text;

namespace Mindora.Infrastructure.Data;

/// <summary>SQLite connection factory and migration runner.</summary>
public sealed class Db
{
    public string Path { get; }
    private readonly string _connectionString;

    public Db(string path)
    {
        Path = path;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        // foreign_keys must be set per connection; WAL lets the receiver and pipeline work concurrently.
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=10000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Applies pending migrations atomically. Refuses to run if an applied migration's checksum changed.</summary>
    public IReadOnlyList<int> Migrate()
    {
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY, name TEXT NOT NULL, checksum TEXT NOT NULL, applied_at TEXT NOT NULL)
            """);
        var applied = new Dictionary<int, string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT version, checksum FROM schema_migrations";
            using var r = cmd.ExecuteReader();
            while (r.Read()) applied[r.GetInt32(0)] = r.GetString(1);
        }

        var newly = new List<int>();
        foreach (var m in Migrations.All.OrderBy(m => m.Version))
        {
            var checksum = Fingerprints.Sha256(m.Sql.ReplaceLineEndings("\n"));
            if (applied.TryGetValue(m.Version, out var existing))
            {
                if (existing != checksum)
                    throw new InvalidOperationException($"Migration {m.Version} ({m.Name}) was modified after being applied (checksum mismatch). Add a new migration instead.");
                continue;
            }
            using var tx = c.BeginTransaction();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = m.Sql;
                cmd.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO schema_migrations(version,name,checksum,applied_at) VALUES($v,$n,$c,$a)";
                cmd.Parameters.AddWithValue("$v", m.Version);
                cmd.Parameters.AddWithValue("$n", m.Name);
                cmd.Parameters.AddWithValue("$c", checksum);
                cmd.Parameters.AddWithValue("$a", Now());
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            newly.Add(m.Version);
        }
        return newly;
    }

    public static int Exec(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static T? Scalar<T>(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        var r = cmd.ExecuteScalar();
        if (r is null || r is DBNull) return default;
        var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)System.Convert.ChangeType(r, t, CultureInfo.InvariantCulture);
    }

    public static List<T> Query<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    /// <summary>Consistent online copy of the database (SQLite backup API).</summary>
    public void BackupTo(string destinationPath)
    {
        using var src = Open();
        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
        dst.Open();
        src.BackupDatabase(dst);
    }

    public string IntegrityCheck()
    {
        using var c = Open();
        return Scalar<string>(c, "PRAGMA integrity_check") ?? "unknown";
    }
}
