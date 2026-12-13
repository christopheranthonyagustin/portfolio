using Microsoft.Data.Sqlite;
using Mindora.Infrastructure.Data;

namespace Mindora.Tests.Integration;

public class MigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mindora-mig-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Migrations_apply_once_and_are_idempotent()
    {
        var db = new Db(Path.Combine(_dir, "m.db"));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], db.Migrate());
        Assert.Empty(db.Migrate());
        using var c = db.Open();
        Assert.Equal(7, Db.Scalar<int>(c, "SELECT COUNT(*) FROM schema_migrations"));
        Assert.Equal("ok", db.IntegrityCheck());
    }

    [Fact]
    public void Edited_migration_is_refused_by_checksum()
    {
        var db = new Db(Path.Combine(_dir, "m.db"));
        db.Migrate();
        using (var c = db.Open()) Db.Exec(c, "UPDATE schema_migrations SET checksum='tampered' WHERE version=1");
        var ex = Assert.Throws<InvalidOperationException>(() => db.Migrate());
        Assert.Contains("checksum", ex.Message);
    }

    [Fact]
    public void Foreign_keys_and_wal_are_enforced_per_connection()
    {
        var db = new Db(Path.Combine(_dir, "m.db"));
        db.Migrate();
        using var c = db.Open();
        Assert.Equal(1, Db.Scalar<int>(c, "PRAGMA foreign_keys"));
        Assert.Equal("wal", Db.Scalar<string>(c, "PRAGMA journal_mode"));
        Assert.Throws<SqliteException>(() => Db.Exec(c, "INSERT INTO chunks(source_id,ordinal,text,chunk_hash,provenance_json,created_at) VALUES(999,0,'x','h','{}','t')"));
    }

    [Fact]
    public void Fts5_is_available_and_audit_is_append_only()
    {
        var db = new Db(Path.Combine(_dir, "m.db"));
        db.Migrate();
        var store = new Store(db);
        store.Audit("test.event", "subject", new { a = 1 });
        using var c = db.Open();
        Db.Exec(c, "INSERT INTO chunks_fts(rowid,text,title,section) VALUES(1,'durable queue leases','t','s')");
        Assert.Equal(1, Db.Scalar<int>(c, "SELECT COUNT(*) FROM chunks_fts WHERE chunks_fts MATCH '\"queue\"'"));
        Assert.Throws<SqliteException>(() => Db.Exec(c, "UPDATE audit SET event='x'"));
    }

    [Fact]
    public void Fts_query_builder_neutralizes_fts_syntax()
    {
        var q = Store.ToFtsQuery("title:secret OR \"x\" NEAR(a b) -c*");
        Assert.DoesNotContain("NEAR(", q);
        Assert.All(q.Split(" OR "), t => Assert.StartsWith("\"", t));
    }
}

public class JobQueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mindora-q-" + Guid.NewGuid().ToString("N"));
    private readonly Store _store;
    public JobQueueTests() { var db = new Db(Path.Combine(_dir, "q.db")); db.Migrate(); _store = new Store(db); }
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Enqueue_is_idempotent_by_dedupe_key()
    {
        Assert.True(_store.Enqueue("scan", "k1", new { }));
        Assert.False(_store.Enqueue("scan", "k1", new { }));
        Assert.Equal(1, _store.JobCounts()["pending"]);
    }

    [Fact]
    public void Claimed_job_is_exclusive_and_completes()
    {
        _store.Enqueue("scan", "k1", new { });
        var a = _store.ClaimNext("w1", TimeSpan.FromMinutes(5));
        Assert.NotNull(a);
        Assert.Null(_store.ClaimNext("w2", TimeSpan.FromMinutes(5)));
        _store.CompleteJob(a!.Id, "w1");
        Assert.Equal(1, _store.JobCounts()["done"]);
    }

    [Fact]
    public void Crashed_worker_job_is_recovered_after_restart()
    {
        _store.Enqueue("scan", "k1", new { });
        var a = _store.ClaimNext("dead-worker", TimeSpan.FromMinutes(30));
        Assert.NotNull(a);
        // New process starts: everything leased by another owner is returned to the queue.
        Assert.Equal(1, _store.RecoverJobs("new-worker"));
        var b = _store.ClaimNext("new-worker", TimeSpan.FromMinutes(5));
        Assert.NotNull(b);
        Assert.Equal(2, b!.Attempts);
        // The stale worker can no longer complete it (fencing by lease owner).
        _store.CompleteJob(a!.Id, "dead-worker");
        Assert.Equal(1, _store.JobCounts()["running"]);
    }

    [Fact]
    public void Failures_back_off_and_become_terminal_after_max_attempts()
    {
        _store.Enqueue("scan", "k1", new { });
        var j = _store.ClaimNext("w", TimeSpan.FromMinutes(1))!;
        _store.FailJob(j.Id, "w", "boom", maxAttempts: 2);
        Assert.Null(_store.ClaimNext("w", TimeSpan.FromMinutes(1))); // backoff delays retry
        using (var c = _store.Db.Open()) Db.Exec(c, "UPDATE jobs SET next_attempt_at='2000-01-01T00:00:00.000Z'");
        j = _store.ClaimNext("w", TimeSpan.FromMinutes(1))!;
        _store.FailJob(j.Id, "w", "boom again", maxAttempts: 2);
        Assert.Equal(1, _store.JobCounts()["failed"]);
        Assert.Equal("boom again", _store.FailedJobs()[0].LastError);
    }

    [Fact]
    public void Concurrent_claims_never_hand_out_a_job_twice()
    {
        for (var i = 0; i < 40; i++) _store.Enqueue("scan", "k" + i, new { });
        var claimed = new System.Collections.Concurrent.ConcurrentBag<long>();
        Parallel.For(0, 6, w =>
        {
            var s = new Store(new Db(_store.Db.Path));
            while (s.ClaimNext("w" + w, TimeSpan.FromMinutes(5)) is { } j) claimed.Add(j.Id);
        });
        Assert.Equal(40, claimed.Count);
        Assert.Equal(40, claimed.Distinct().Count());
    }
}

