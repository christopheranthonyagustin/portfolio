using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mindora.Core.Evaluation;
using Mindora.Infrastructure.Data;

namespace Mindora.App.Evaluation;

public sealed record EvalRunRow(string Id, string StartedAt, string Label, string DatasetId, string DatasetVersion, string DatasetHash, string Experiment,
    string IndexKey, string Embedder, string VectorBackend, string Generator, bool Accepted, string? AcceptReason, string Status);

/// <summary>Group summary of one suite: ranking metrics (mean, 95% half-width) or other measures (mean), with the sample size.</summary>
public sealed record SuiteSummary(string Suite, string Group, int Queries, Dictionary<string, double> Mean, Dictionary<string, double> Ci95);

/// <summary>
/// Benchmark history in its own SQLite file (&lt;DataPath&gt;/eval/history.db, never the production database):
/// runs with their configuration and dataset version, per-group summaries, per-query outcomes, accepted baselines.
/// </summary>
public sealed class EvalHistory(string path)
{
    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        Db.Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS runs(
              id TEXT PRIMARY KEY, started_at TEXT NOT NULL, finished_at TEXT, label TEXT NOT NULL DEFAULT '',
              dataset_id TEXT NOT NULL, dataset_version TEXT NOT NULL, dataset_hash TEXT NOT NULL, corpus TEXT NOT NULL,
              experiment TEXT NOT NULL, experiment_json TEXT NOT NULL, index_key TEXT NOT NULL, embedder TEXT NOT NULL,
              vector_backend TEXT NOT NULL, generator TEXT NOT NULL, index_stats_json TEXT NOT NULL DEFAULT '{}',
              resources_json TEXT NOT NULL DEFAULT '{}', issues_json TEXT NOT NULL DEFAULT '[]', extra_json TEXT NOT NULL DEFAULT '{}',
              status TEXT NOT NULL, accepted INTEGER NOT NULL DEFAULT 0, accepted_at TEXT, accept_reason TEXT);
            CREATE TABLE IF NOT EXISTS suite_summaries(
              run_id TEXT NOT NULL REFERENCES runs(id), suite TEXT NOT NULL, grp TEXT NOT NULL, queries INTEGER NOT NULL,
              mean_json TEXT NOT NULL, ci_json TEXT NOT NULL, PRIMARY KEY(run_id, suite, grp));
            CREATE TABLE IF NOT EXISTS query_results(
              run_id TEXT NOT NULL REFERENCES runs(id), suite TEXT NOT NULL, query_id TEXT NOT NULL, category TEXT NOT NULL, type TEXT NOT NULL,
              metrics_json TEXT, measures_json TEXT NOT NULL, latency_ms REAL NOT NULL, top_json TEXT NOT NULL, failure TEXT,
              PRIMARY KEY(run_id, suite, query_id));
            """);
        return c;
    }

    public static string NewRunId() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];

    public IEnumerable<string> KnownHashes(string datasetId, string version)
    {
        using var c = Open();
        return Db.Query(c, "SELECT DISTINCT dataset_hash FROM runs WHERE dataset_id=$d AND dataset_version=$v", r => r.GetString(0), ("$d", datasetId), ("$v", version));
    }

    public void Save(string runId, string startedAt, string label, BenchmarkDataset d, ExperimentConfig cfg, EvalIndex index, string generator,
        BenchmarkResult result, IReadOnlyList<SuiteSummary> summaries, object extra)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Db.Exec(c, """
            INSERT INTO runs(id,started_at,finished_at,label,dataset_id,dataset_version,dataset_hash,corpus,experiment,experiment_json,index_key,embedder,vector_backend,generator,index_stats_json,resources_json,issues_json,extra_json,status)
            VALUES($id,$s,$f,$l,$d,$v,$h,$c,$e,$ej,$k,$emb,$vb,$g,$is,$res,$iss,$x,'complete')
            """,
            ("$id", runId), ("$s", startedAt), ("$f", Db.Now()), ("$l", label), ("$d", d.Id), ("$v", d.Version), ("$h", d.ContentHash), ("$c", d.Corpus),
            ("$e", cfg.Name), ("$ej", cfg.ToJson()), ("$k", index.IndexKey), ("$emb", index.EmbeddingFingerprint ?? index.Embedder.Model), ("$vb", index.Vectors.Name),
            ("$g", generator), ("$is", JsonSerializer.Serialize(index.Stats)), ("$res", JsonSerializer.Serialize(result.Resources)),
            ("$iss", JsonSerializer.Serialize(result.Issues)), ("$x", JsonSerializer.Serialize(extra)));
        foreach (var s in summaries)
            Db.Exec(c, "INSERT INTO suite_summaries(run_id,suite,grp,queries,mean_json,ci_json) VALUES($r,$s,$g,$q,$m,$ci)",
                ("$r", runId), ("$s", s.Suite), ("$g", s.Group), ("$q", s.Queries), ("$m", JsonSerializer.Serialize(s.Mean)), ("$ci", JsonSerializer.Serialize(s.Ci95)));
        foreach (var o in result.Outcomes)
            Db.Exec(c, "INSERT INTO query_results(run_id,suite,query_id,category,type,metrics_json,measures_json,latency_ms,top_json,failure) VALUES($r,$s,$q,$c,$t,$m,$me,$l,$top,$f)",
                ("$r", runId), ("$s", o.Suite), ("$q", o.QueryId), ("$c", o.Category), ("$t", o.Type),
                ("$m", o.Metrics is null ? null : JsonSerializer.Serialize(QueryMetrics.Names.Zip(o.Metrics.Values).ToDictionary(x => x.First, x => x.Second))),
                ("$me", JsonSerializer.Serialize(o.Measures)), ("$l", o.LatencyMs), ("$top", JsonSerializer.Serialize(o.Top)), ("$f", o.Failure));
        tx.Commit();
    }

    public List<EvalRunRow> Runs(int limit = 50, string? datasetId = null)
    {
        using var c = Open();
        return Db.Query(c, """
            SELECT id,started_at,label,dataset_id,dataset_version,dataset_hash,experiment,index_key,embedder,vector_backend,generator,accepted,accept_reason,status
            FROM runs WHERE ($d IS NULL OR dataset_id=$d) ORDER BY started_at DESC, id DESC LIMIT $l
            """, r => new EvalRunRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetInt32(11) == 1, r.IsDBNull(12) ? null : r.GetString(12), r.GetString(13)),
            ("$d", datasetId), ("$l", limit));
    }

    public EvalRunRow? Run(string id) => Runs(10_000).FirstOrDefault(r => r.Id == id || r.Id.StartsWith(id, StringComparison.Ordinal));

    /// <summary>The accepted baseline for a dataset version and experiment name (latest acceptance wins).</summary>
    public EvalRunRow? Baseline(string datasetId, string version, string experiment)
    {
        using var c = Open();
        var id = Db.Scalar<string>(c, "SELECT id FROM runs WHERE accepted=1 AND dataset_id=$d AND dataset_version=$v AND experiment=$e ORDER BY accepted_at DESC LIMIT 1",
            ("$d", datasetId), ("$v", version), ("$e", experiment));
        return id is null ? null : Run(id);
    }

    public void Accept(string runId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Accepting a baseline needs a reason (--reason \"...\").");
        using var c = Open();
        if (Db.Exec(c, "UPDATE runs SET accepted=1, accepted_at=$t, accept_reason=$r WHERE id=$id", ("$t", Db.Now()), ("$r", reason), ("$id", runId)) == 0)
            throw new ArgumentException($"No run '{runId}'.");
    }

    public List<SuiteSummary> Summaries(string runId)
    {
        using var c = Open();
        return Db.Query(c, "SELECT suite,grp,queries,mean_json,ci_json FROM suite_summaries WHERE run_id=$r ORDER BY suite,grp",
            r => new SuiteSummary(r.GetString(0), r.GetString(1), r.GetInt32(2), JsonSerializer.Deserialize<Dictionary<string, double>>(r.GetString(3))!,
                JsonSerializer.Deserialize<Dictionary<string, double>>(r.GetString(4))!), ("$r", runId));
    }

    public sealed record StoredOutcome(string Suite, string QueryId, string Category, string Type, Dictionary<string, double>? Metrics, Dictionary<string, double> Measures, double LatencyMs, string? Failure);

    public List<StoredOutcome> Outcomes(string runId)
    {
        using var c = Open();
        return Db.Query(c, "SELECT suite,query_id,category,type,metrics_json,measures_json,latency_ms,failure FROM query_results WHERE run_id=$r",
            r => new StoredOutcome(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : JsonSerializer.Deserialize<Dictionary<string, double>>(r.GetString(4)),
                JsonSerializer.Deserialize<Dictionary<string, double>>(r.GetString(5))!, r.GetDouble(6), r.IsDBNull(7) ? null : r.GetString(7)), ("$r", runId));
    }

    public string RunField(string runId, string column)
    {
        if (column is not ("experiment_json" or "index_stats_json" or "resources_json" or "issues_json" or "extra_json" or "corpus")) throw new ArgumentException(column);
        using var c = Open();
        return Db.Scalar<string>(c, $"SELECT {column} FROM runs WHERE id=$r", ("$r", runId)) ?? "";
    }
}
