using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Mindora.Core.Dedup;
using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Infrastructure.Data;

public sealed record SourceRow
{
    public long Id { get; init; }
    public string Identity { get; init; } = "";
    public SourceKind Kind { get; init; }
    public string Uri { get; init; } = "";
    public string? Path { get; init; }
    public string? Url { get; init; }
    public string Title { get; init; } = "";
    public string ContentHash { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public ulong SimHash { get; init; }
    public long SizeBytes { get; init; }
    public string? ModifiedAt { get; init; }
    public SourceStatus Status { get; init; }
    public MediaStatus? MediaStatus { get; init; }
    public EvidenceStatus EvidenceStatus { get; init; } = EvidenceStatus.Unverified;
    public long? LinkedToSourceId { get; init; }
    public int Version { get; init; } = 1;
    public string? MindoraId { get; init; }
    public string MetadataJson { get; init; } = "{}";
    public string? Error { get; init; }
    public int Attempts { get; init; }
}

public sealed record JobRow(long Id, string Kind, string DedupeKey, string PayloadJson, string Status, int Attempts, string? LastError);

/// <summary>All persistence for Mindora (source registry, chunks, FTS, dedup decisions, graph, queue, audit).</summary>
public sealed partial class Store(Db db)
{
    public Db Db { get; } = db;

    // ---------------------------------------------------------------- audit
    public void Audit(string evt, string? subject, object? detail = null)
    {
        using var c = Db.Open();
        Audit(c, evt, subject, detail);
    }

    public static void Audit(SqliteConnection c, string evt, string? subject, object? detail = null, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit(at,event,subject,detail_json) VALUES($a,$e,$s,$d)";
        cmd.Parameters.AddWithValue("$a", Db.Now());
        cmd.Parameters.AddWithValue("$e", evt);
        cmd.Parameters.AddWithValue("$s", (object?)subject ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$d", JsonSerializer.Serialize(detail ?? new { }));
        cmd.ExecuteNonQuery();
    }

    public List<(string At, string Event, string? Subject, string Detail)> RecentAudit(int limit = 50, string? eventPrefix = null)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT at,event,subject,detail_json FROM audit WHERE ($p IS NULL OR event LIKE $p || '%') ORDER BY id DESC LIMIT $l",
            r => (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)), ("$p", eventPrefix), ("$l", limit));
    }

    /// <summary>Files received from a chat and filed in the vault (from the append-only audit; a file linked to two chats is listed in both).</summary>
    public List<(string File, string? Note)> AttachmentsFor(string provider, string conversationId)
    {
        using var c = Db.Open();
        return Db.Query(c, """
            SELECT json_extract(detail_json,'$.file'), MAX(json_extract(detail_json,'$.note')) FROM audit
            WHERE event='attachment.linked' AND json_extract(detail_json,'$.provider')=$p AND json_extract(detail_json,'$.conversationId')=$c
              AND json_extract(detail_json,'$.file') IS NOT NULL
            GROUP BY 1 ORDER BY MIN(id)
            """, r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)), ("$p", provider), ("$c", conversationId));
    }

    // ---------------------------------------------------------------- sources
    private const string SourceCols = "id,identity,kind,uri,path,url,title,content_hash,fingerprint,simhash,size_bytes,modified_at,status,media_status,evidence_status,linked_to_source_id,version,mindora_id,metadata_json,error,attempts";

    private static SourceRow MapSource(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        Identity = r.GetString(1),
        Kind = Enum.Parse<SourceKind>(r.GetString(2)),
        Uri = r.GetString(3),
        Path = r.IsDBNull(4) ? null : r.GetString(4),
        Url = r.IsDBNull(5) ? null : r.GetString(5),
        Title = r.GetString(6),
        ContentHash = r.GetString(7),
        Fingerprint = r.GetString(8),
        SimHash = unchecked((ulong)r.GetInt64(9)),
        SizeBytes = r.GetInt64(10),
        ModifiedAt = r.IsDBNull(11) ? null : r.GetString(11),
        Status = Enum.Parse<SourceStatus>(r.GetString(12)),
        MediaStatus = r.IsDBNull(13) ? null : Enum.Parse<MediaStatus>(r.GetString(13)),
        EvidenceStatus = Enum.Parse<EvidenceStatus>(r.GetString(14)),
        LinkedToSourceId = r.IsDBNull(15) ? null : r.GetInt64(15),
        Version = r.GetInt32(16),
        MindoraId = r.IsDBNull(17) ? null : r.GetString(17),
        MetadataJson = r.GetString(18),
        Error = r.IsDBNull(19) ? null : r.GetString(19),
        Attempts = r.GetInt32(20)
    };

    public SourceRow? GetSource(long id)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE id=$id", MapSource, ("$id", id)).FirstOrDefault();
    }

    public SourceRow? GetSourceByIdentity(string identity)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE identity=$i", MapSource, ("$i", identity)).FirstOrDefault();
    }

    public List<SourceRow> ListSources(SourceKind? kind = null, SourceStatus? status = null, string? identityPrefix = null)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE ($k IS NULL OR kind=$k) AND ($s IS NULL OR status=$s) AND ($p IS NULL OR identity LIKE $p || '%') ORDER BY id",
            MapSource, ("$k", kind?.ToString()), ("$s", status?.ToString()), ("$p", identityPrefix));
    }

    public long InsertSource(SourceRow s)
    {
        using var c = Db.Open();
        var now = Db.Now();
        return Db.Scalar<long>(c, """
            INSERT INTO sources(identity,kind,uri,path,url,title,content_hash,fingerprint,simhash,size_bytes,modified_at,status,media_status,evidence_status,linked_to_source_id,version,mindora_id,metadata_json,error,attempts,created_at,updated_at,first_seen_at,last_seen_at)
            VALUES($identity,$kind,$uri,$path,$url,$title,$hash,$fp,$sim,$size,$mod,$status,$media,$ev,$link,$ver,$mid,$meta,$err,0,$now,$now,$now,$now)
            RETURNING id
            """,
            ("$identity", s.Identity), ("$kind", s.Kind.ToString()), ("$uri", s.Uri), ("$path", s.Path), ("$url", s.Url),
            ("$title", s.Title), ("$hash", s.ContentHash), ("$fp", s.Fingerprint), ("$sim", unchecked((long)s.SimHash)),
            ("$size", s.SizeBytes), ("$mod", s.ModifiedAt), ("$status", s.Status.ToString()), ("$media", s.MediaStatus?.ToString()),
            ("$ev", s.EvidenceStatus.ToString()), ("$link", s.LinkedToSourceId), ("$ver", s.Version), ("$mid", s.MindoraId),
            ("$meta", s.MetadataJson), ("$err", s.Error), ("$now", now));
    }

    public void UpdateSourceContent(long id, string contentHash, string fingerprint, ulong simHash, long size, string? modifiedAt, string title, int version, SourceStatus status, string? mindoraId, string metadataJson)
    {
        using var c = Db.Open();
        Db.Exec(c, """
            UPDATE sources SET content_hash=$h, fingerprint=$f, simhash=$s, size_bytes=$sz, modified_at=$m, title=$t, version=$v,
              status=$st, mindora_id=$mid, metadata_json=$meta, error=NULL, linked_to_source_id=NULL, missing_since=NULL, updated_at=$now WHERE id=$id
            """,
            ("$h", contentHash), ("$f", fingerprint), ("$s", unchecked((long)simHash)), ("$sz", size), ("$m", modifiedAt), ("$t", title),
            ("$v", version), ("$st", status.ToString()), ("$mid", mindoraId), ("$meta", metadataJson), ("$now", Db.Now()), ("$id", id));
    }

    public void TouchSource(long id, string contentHash, string? modifiedAt, long size)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET content_hash=$h, modified_at=$m, size_bytes=$s, updated_at=$now WHERE id=$id",
            ("$h", contentHash), ("$m", modifiedAt), ("$s", size), ("$now", Db.Now()), ("$id", id));
    }

    public void SetSourceStatus(long id, SourceStatus status, string? error = null, MediaStatus? media = null, bool incrementAttempts = false)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET status=$s, error=$e, media_status=COALESCE($m, media_status), attempts=attempts+$inc, updated_at=$now, last_indexed_at=CASE WHEN $s='Indexed' THEN $now ELSE last_indexed_at END, missing_since=CASE WHEN $s IN ('Missing','Deleted') THEN COALESCE(missing_since,$now) ELSE NULL END WHERE id=$id",
            ("$s", status.ToString()), ("$e", error), ("$m", media?.ToString()), ("$inc", incrementAttempts ? 1 : 0), ("$now", Db.Now()), ("$id", id));
    }

    public void SetEvidenceStatus(long id, EvidenceStatus status)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET evidence_status=$s, updated_at=$now WHERE id=$id", ("$s", status.ToString()), ("$now", Db.Now()), ("$id", id));
    }

    public void LinkSource(long id, long toId)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET linked_to_source_id=$t, status=$s, updated_at=$now WHERE id=$id",
            ("$t", toId), ("$s", nameof(SourceStatus.Skipped)), ("$now", Db.Now()), ("$id", id));
    }

    public List<SourceRow> SourcesLinkedTo(long id)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE linked_to_source_id=$id", MapSource, ("$id", id));
    }

    public void Unlink(long id)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET linked_to_source_id=NULL, status='Registered', updated_at=$now WHERE id=$id", ("$now", Db.Now()), ("$id", id));
    }

    public void SaveRawText(long sourceId, string text, string extractor)
    {
        using var c = Db.Open();
        Db.Exec(c, """
            INSERT INTO source_text(source_id,raw_text,extractor,extracted_at) VALUES($id,$t,$e,$now)
            ON CONFLICT(source_id) DO UPDATE SET raw_text=excluded.raw_text, extractor=excluded.extractor, extracted_at=excluded.extracted_at;
            UPDATE sources SET last_extracted_at=$now WHERE id=$id;
            """, ("$id", sourceId), ("$t", text), ("$e", extractor), ("$now", Db.Now()));
    }

    public string? GetRawText(long sourceId)
    {
        using var c = Db.Open();
        return Db.Scalar<string>(c, "SELECT raw_text FROM source_text WHERE source_id=$id", ("$id", sourceId));
    }

    public void AddVersion(long sourceId, int version, string contentHash, string fingerprint, string rawText)
    {
        using var c = Db.Open();
        Db.Exec(c, "INSERT OR IGNORE INTO source_versions(source_id,version,content_hash,fingerprint,raw_text,created_at) VALUES($s,$v,$h,$f,$t,$now)",
            ("$s", sourceId), ("$v", version), ("$h", contentHash), ("$f", fingerprint), ("$t", rawText), ("$now", Db.Now()));
    }

    public int CountVersions(long sourceId)
    {
        using var c = Db.Open();
        return Db.Scalar<int>(c, "SELECT COUNT(*) FROM source_versions WHERE source_id=$s", ("$s", sourceId));
    }

    public void AddDedupDecision(long? sourceId, string identity, DedupDecision d)
    {
        using var c = Db.Open();
        Db.Exec(c, "INSERT INTO dedup_decisions(source_id,identity,action,layer,reason,related_source_id,similarity,created_at) VALUES($s,$i,$a,$l,$r,$rel,$sim,$now)",
            ("$s", sourceId), ("$i", identity), ("$a", d.Action.ToString()), ("$l", d.Layer), ("$r", d.Reason), ("$rel", d.RelatedSourceId), ("$sim", d.Similarity), ("$now", Db.Now()));
    }

    public List<(string Identity, string Action, string Layer, string Reason, long? Related, double? Similarity)> DedupDecisions(long? sourceId = null, int limit = 200)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT identity,action,layer,reason,related_source_id,similarity FROM dedup_decisions WHERE ($s IS NULL OR source_id=$s) ORDER BY id DESC LIMIT $l",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? (long?)null : r.GetInt64(4), r.IsDBNull(5) ? (double?)null : r.GetDouble(5)),
            ("$s", sourceId), ("$l", limit));
    }

    // ---------------------------------------------------------------- chunks + FTS
    /// <summary>
    /// Replaces a source's chunks (and FTS rows) atomically, keeping every chunk whose text did not change: its id,
    /// and therefore its vector, survive. Only new or changed text gets new chunk ids (and is embedded/upserted).
    /// Returns the ids of the chunks that were added.
    /// </summary>
    public IReadOnlyList<long> ReplaceChunks(long sourceId, string title, IReadOnlyList<ChunkDraft> drafts, Func<ChunkDraft, Provenance> provenance)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var old = Db.Query(c, "SELECT id, chunk_hash FROM chunks WHERE source_id=$s ORDER BY ordinal", r => (Id: r.GetInt64(0), Hash: r.GetString(1)), ("$s", sourceId));
        var pool = old.GroupBy(o => o.Hash).ToDictionary(g => g.Key, g => new Queue<long>(g.Select(x => x.Id)));
        var keep = new List<(long Id, ChunkDraft Draft)>();
        var add = new List<ChunkDraft>();
        foreach (var d in drafts)
        {
            var h = Fingerprints.ContentFingerprint(d.Text);
            if (pool.TryGetValue(h, out var q) && q.Count > 0) keep.Add((q.Dequeue(), d));
            else add.Add(d);
        }
        var kept = keep.Select(k => k.Id).ToHashSet();
        var removed = old.Where(o => !kept.Contains(o.Id)).Select(o => o.Id).ToList();
        foreach (var id in removed)
        {
            Db.Exec(c, "DELETE FROM chunks_fts WHERE rowid=$id", ("$id", id));
            Db.Exec(c, "DELETE FROM chunks WHERE id=$id", ("$id", id));
        }
        // Kept chunks may move position: park ordinals first to respect UNIQUE(source_id, ordinal).
        foreach (var (id, _) in keep) Db.Exec(c, "UPDATE chunks SET ordinal = -1 - id WHERE id=$id", ("$id", id));
        foreach (var (id, d) in keep)
        {
            Db.Exec(c, "UPDATE chunks SET ordinal=$o, section=$sec, page=$p, sheet=$sh, ts=$ts, provenance_json=$prov WHERE id=$id",
                ("$o", d.Ordinal), ("$sec", d.Section), ("$p", d.Page), ("$sh", d.Sheet), ("$ts", d.Timestamp), ("$prov", JsonSerializer.Serialize(provenance(d))), ("$id", id));
            Db.Exec(c, "DELETE FROM chunks_fts WHERE rowid=$id", ("$id", id));
            Db.Exec(c, "INSERT INTO chunks_fts(rowid,text,title,section) VALUES($id,$t,$ti,$s)", ("$id", id), ("$t", d.Text), ("$ti", title), ("$s", d.Section ?? ""));
        }
        if (old.Count > 0) Audit(c, "chunks.diff", sourceId.ToString(), new { kept = keep.Count, added = add.Count, removed = removed.Count }, tx);
        var ids = new List<long>();
        foreach (var d in add)
        {
            // Never reuse the id of a removed chunk whose vector is still waiting to be deleted (SQLite would hand
            // out max(id)+1 again): the pending deletion would otherwise remove the new chunk's vector.
            var id = Db.Scalar<long>(c, """
                INSERT INTO chunks(id,source_id,ordinal,text,chunk_hash,section,page,sheet,ts,provenance_json,created_at)
                VALUES(MAX(COALESCE((SELECT MAX(id) FROM chunks),0), COALESCE((SELECT MAX(chunk_id) FROM vector_tombstones),0)) + 1,
                       $s,$o,$t,$h,$sec,$p,$sh,$ts,$prov,$now) RETURNING id
                """,
                ("$s", sourceId), ("$o", d.Ordinal), ("$t", d.Text), ("$h", Fingerprints.ContentFingerprint(d.Text)), ("$sec", d.Section),
                ("$p", d.Page), ("$sh", d.Sheet), ("$ts", d.Timestamp), ("$prov", JsonSerializer.Serialize(provenance(d))), ("$now", Db.Now()));
            Db.Exec(c, "INSERT INTO chunks_fts(rowid,text,title,section) VALUES($id,$t,$ti,$s)", ("$id", id), ("$t", d.Text), ("$ti", title), ("$s", d.Section ?? ""));
            ids.Add(id);
        }
        tx.Commit();
        return ids;
    }

    /// <summary>Changes a source's title (registry and lexical index) without touching its content.</summary>
    public void Retitle(long sourceId, string title)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        Db.Exec(c, "UPDATE sources SET title=$t, updated_at=$now WHERE id=$id", ("$t", title), ("$now", Db.Now()), ("$id", sourceId));
        foreach (var (id, text, section) in Db.Query(c, "SELECT id, text, section FROM chunks WHERE source_id=$s", r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2)), ("$s", sourceId)))
        {
            Db.Exec(c, "DELETE FROM chunks_fts WHERE rowid=$id", ("$id", id));
            Db.Exec(c, "INSERT INTO chunks_fts(rowid,text,title,section) VALUES($id,$t,$ti,$s)", ("$id", id), ("$t", text), ("$ti", title), ("$s", section));
        }
        tx.Commit();
    }

    public void DeleteChunks(long sourceId)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var old = Db.Query(c, "SELECT id FROM chunks WHERE source_id=$s", r => r.GetInt64(0), ("$s", sourceId));
        foreach (var id in old) Db.Exec(c, "DELETE FROM chunks_fts WHERE rowid=$id", ("$id", id));
        Db.Exec(c, "DELETE FROM chunks WHERE source_id=$s", ("$s", sourceId));
        tx.Commit();
    }

    public sealed record ChunkRow(long Id, long SourceId, int Ordinal, string Text, string ChunkHash, string? Section, int? Page, string? Sheet, string ProvenanceJson);

    public List<ChunkRow> ChunksForSource(long sourceId)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id,source_id,ordinal,text,chunk_hash,section,page,sheet,provenance_json FROM chunks WHERE source_id=$s ORDER BY ordinal",
            MapChunk, ("$s", sourceId));
    }

    public ChunkRow? GetChunkRow(long id)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id,source_id,ordinal,text,chunk_hash,section,page,sheet,provenance_json FROM chunks WHERE id=$id", MapChunk, ("$id", id)).FirstOrDefault();
    }

    private static ChunkRow MapChunk(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8));

    /// <summary>Chunks not yet in the vector store for the given model (or whose text changed).</summary>
    public List<ChunkRow> ChunksNeedingVectors(string model, int limit)
    {
        using var c = Db.Open();
        return Db.Query(c, """
            SELECT c.id,c.source_id,c.ordinal,c.text,c.chunk_hash,c.section,c.page,c.sheet,c.provenance_json
            FROM chunks c JOIN sources s ON s.id=c.source_id
            LEFT JOIN vector_sync v ON v.chunk_id=c.id
            WHERE (v.chunk_id IS NULL OR v.chunk_hash<>c.chunk_hash OR v.model<>$m) AND s.status IN ('Chunked','Indexed','Published')
            ORDER BY c.id LIMIT $l
            """, MapChunk, ("$m", model), ("$l", limit));
    }

    public void MarkVectorSynced(IEnumerable<(long ChunkId, string Hash)> chunks, string model)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var (id, hash) in chunks)
            Db.Exec(c, "INSERT INTO vector_sync(chunk_id,chunk_hash,model,synced_at) VALUES($c,$h,$m,$now) ON CONFLICT(chunk_id) DO UPDATE SET chunk_hash=excluded.chunk_hash, model=excluded.model, synced_at=excluded.synced_at",
                ("$c", id), ("$h", hash), ("$m", model), ("$now", Db.Now()));
        tx.Commit();
    }

    public List<long> VectorTombstones(int limit = 10_000)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT chunk_id FROM vector_tombstones LIMIT $l", r => r.GetInt64(0), ("$l", limit));
    }

    public void ClearVectorTombstones(IEnumerable<long> ids)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var id in ids) Db.Exec(c, "DELETE FROM vector_tombstones WHERE chunk_id=$id", ("$id", id));
        tx.Commit();
    }

    public void ClearVectorSync()
    {
        using var c = Db.Open();
        Db.Exec(c, "DELETE FROM vector_sync");
    }

    public List<long> AllChunkIds()
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id FROM chunks", r => r.GetInt64(0));
    }

    public List<long> VectorSyncedIds()
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT chunk_id FROM vector_sync", r => r.GetInt64(0));
    }

    public float[]? GetCachedEmbedding(string chunkHash, string model)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT vector FROM embeddings WHERE chunk_hash=$h AND model=$m";
        cmd.Parameters.AddWithValue("$h", chunkHash);
        cmd.Parameters.AddWithValue("$m", model);
        if (cmd.ExecuteScalar() is not byte[] blob) return null;
        var v = new float[blob.Length / 4];
        Buffer.BlockCopy(blob, 0, v, 0, blob.Length);
        return v;
    }

    public void PutCachedEmbedding(string chunkHash, string model, float[] vector)
    {
        using var c = Db.Open();
        var blob = new byte[vector.Length * 4];
        Buffer.BlockCopy(vector, 0, blob, 0, blob.Length);
        Db.Exec(c, "INSERT OR REPLACE INTO embeddings(chunk_hash,model,dim,vector,created_at) VALUES($h,$m,$d,$v,$now)",
            ("$h", chunkHash), ("$m", model), ("$d", vector.Length), ("$v", blob), ("$now", Db.Now()));
    }

    public int DeleteEmbeddings(string model)
    {
        using var c = Db.Open();
        return Db.Exec(c, "DELETE FROM embeddings WHERE model=$m", ("$m", model));
    }

    public int CountEmbeddings(string? model = null)
    {
        using var c = Db.Open();
        return Db.Scalar<int>(c, "SELECT COUNT(*) FROM embeddings WHERE ($m IS NULL OR model=$m)", ("$m", model));
    }

    /// <summary>BM25 lexical search over chunks (SQLite FTS5).</summary>
    public List<RetrievedChunk> LexicalSearch(string query, int limit, IReadOnlyCollection<long>? restrictToSources = null, string? columnWeights = null, bool excludeChats = false)
    {
        var fts = ToFtsQuery(query);
        if (fts.Length == 0) return [];
        var w = ParseColumnWeights(columnWeights);
        using var c = Db.Open();
        var rows = Db.Query(c, $"""
            SELECT c.id, c.source_id, c.text, s.uri, s.title, c.section, c.page, c.sheet, s.kind, s.evidence_status, bm25(chunks_fts, {w}) AS rank
            FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid JOIN sources s ON s.id = c.source_id
            WHERE chunks_fts MATCH $q AND s.linked_to_source_id IS NULL {(excludeChats ? "AND s.kind <> 'ConversationTurn' AND s.uri NOT LIKE 'conv:%'" : "")}
            ORDER BY rank LIMIT $l
            """, r => new RetrievedChunk
        {
            ChunkId = r.GetInt64(0), SourceId = r.GetInt64(1), Text = r.GetString(2), SourceUri = r.GetString(3), Title = r.GetString(4),
            Section = r.IsDBNull(5) ? null : r.GetString(5), Page = r.IsDBNull(6) ? null : r.GetInt32(6), Sheet = r.IsDBNull(7) ? null : r.GetString(7),
            Kind = Enum.Parse<SourceKind>(r.GetString(8)), Status = Enum.Parse<EvidenceStatus>(r.GetString(9)),
            LexicalScore = -r.GetDouble(10), Score = -r.GetDouble(10), Retriever = "lexical"
        }, ("$q", fts), ("$l", restrictToSources is null ? limit : limit * 5));
        var result = restrictToSources is null ? rows : rows.Where(x => restrictToSources.Contains(x.SourceId)).Take(limit).ToList();
        for (var i = 0; i < result.Count; i++) result[i].LexicalRank = i + 1;
        return result;
    }

    /// <summary>Modified time, first-ingested time and version of sources (evidence provenance).</summary>
    public Dictionary<long, (string? Modified, string? Ingested, int Version)> SourceTimes(IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return [];
        using var c = Db.Open();
        return Db.Query(c, $"SELECT id, modified_at, created_at, version FROM sources WHERE id IN ({string.Join(",", list)})",
            r => (Id: r.GetInt64(0), Modified: r.IsDBNull(1) ? null : r.GetString(1), Ingested: r.IsDBNull(2) ? null : r.GetString(2), Version: r.GetInt32(3)))
            .ToDictionary(x => x.Id, x => (x.Modified, x.Ingested, x.Version));
    }

    /// <summary>BM25 column weights (text, title, section) as SQL literals; only numbers are accepted.</summary>
    public static string ParseColumnWeights(string? weights)
    {
        if (string.IsNullOrWhiteSpace(weights)) return "1.0, 0.6, 0.4";
        var parts = weights.Split(",", StringSplitOptions.TrimEntries);
        if (parts.Length != 3) throw new ArgumentException("LexicalColumnWeights needs three numbers: text, title, section.");
        return string.Join(", ", parts.Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).Select(d => d.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture)));
    }

    public List<RetrievedChunk> GetChunks(IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return [];
        using var c = Db.Open();
        var result = new List<RetrievedChunk>();
        foreach (var batch in list.Chunk(400))
        {
            var inList = string.Join(",", batch);
            result.AddRange(Db.Query(c, $"""
                SELECT c.id, c.source_id, c.text, s.uri, s.title, c.section, c.page, c.sheet, s.kind, s.evidence_status
                FROM chunks c JOIN sources s ON s.id=c.source_id WHERE c.id IN ({inList})
                """, r => new RetrievedChunk
            {
                ChunkId = r.GetInt64(0), SourceId = r.GetInt64(1), Text = r.GetString(2), SourceUri = r.GetString(3), Title = r.GetString(4),
                Section = r.IsDBNull(5) ? null : r.GetString(5), Page = r.IsDBNull(6) ? null : r.GetInt32(6), Sheet = r.IsDBNull(7) ? null : r.GetString(7),
                Kind = Enum.Parse<SourceKind>(r.GetString(8)), Status = Enum.Parse<EvidenceStatus>(r.GetString(9))
            }));
        }
        return result;
    }

    /// <summary>Converts free text into a safe FTS5 query: quoted terms OR-ed together (no FTS syntax injection).</summary>
    /// <summary>How many chunks contain each term (any form; word terms by prefix) and how many chunks there are.</summary>
    public Mindora.Core.Retrieval.TermRarity TermRarity(IReadOnlyList<Mindora.Core.Retrieval.QueryTerm> terms, bool excludeChats)
    {
        using var c = Db.Open();
        var filter = excludeChats ? "AND s.kind <> 'ConversationTurn' AND s.uri NOT LIKE 'conv:%'" : "";
        var total = Db.Query(c, $"SELECT count(*) FROM chunks c JOIN sources s ON s.id = c.source_id WHERE s.linked_to_source_id IS NULL {filter}", r => r.GetInt64(0)).Single();
        var df = new Dictionary<string, long>();
        foreach (var t in terms.Take(12))
        {
            var match = string.Join(" OR ", t.Variants.Select(v => FtsTerm().Matches(v).Select(m => m.Value).ToList()).Where(p => p.Count > 0)
                .Select(p => "\"" + string.Join(" ", p).Replace("\"", "") + "\"" + (t.IsIdentifier ? "" : "*")).Distinct());
            if (match.Length == 0) continue;
            try
            {
                df[t.Text] = Db.Query(c, $"SELECT count(*) FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid JOIN sources s ON s.id = c.source_id WHERE chunks_fts MATCH $q AND s.linked_to_source_id IS NULL {filter}",
                    r => r.GetInt64(0), ("$q", match)).Single();
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
        }
        return new(total, df);
    }

    public static string ToFtsQuery(string query)
    {
        var terms = FtsTerm().Matches(query.ToLowerInvariant()).Select(m => m.Value)
            .Where(t => t.Length > 1 && !Stopwords.Contains(t)).Distinct().Take(24).ToList();
        // Multi-part identifiers also as a phrase and joined ("bge m3" finds "bge-m3", "BGE M3", "bgem3"): fix 3, 2026-12-13.
        foreach (var p in Mindora.Core.Retrieval.QueryNormalizer.FtsPhrases(Mindora.Core.Retrieval.QueryNormalizer.Normalize(query)))
            if (!terms.Contains(p) && terms.Count < 30) terms.Add(p);
        return string.Join(" OR ", terms.Select(t => "\"" + t.Replace("\"", "") + "\""));
    }

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","a","an","and","or","of","to","in","on","for","is","are","was","were","be","by","with","as","at","it","this","that",
        "what","which","who","how","why","when","where","do","does","did","my","me","i","you","your","from","about","can","should","would","there","their"
    };

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}_\-.]*")]
    private static partial Regex FtsTerm();

    // ---------------------------------------------------------------- graph
    public void ReplaceGraph(long sourceId, IEnumerable<(string Kind, string Target, string? Heading)> links, IEnumerable<string> tags, IEnumerable<string> aliases)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        Db.Exec(c, "DELETE FROM links WHERE from_source_id=$s", ("$s", sourceId));
        Db.Exec(c, "DELETE FROM tags WHERE source_id=$s", ("$s", sourceId));
        Db.Exec(c, "DELETE FROM aliases WHERE source_id=$s", ("$s", sourceId));
        foreach (var (kind, target, heading) in links)
            Db.Exec(c, "INSERT INTO links(from_source_id,kind,target,heading) VALUES($s,$k,$t,$h)", ("$s", sourceId), ("$k", kind), ("$t", target), ("$h", heading));
        foreach (var t in tags.Distinct(StringComparer.OrdinalIgnoreCase))
            Db.Exec(c, "INSERT OR IGNORE INTO tags(source_id,tag) VALUES($s,$t)", ("$s", sourceId), ("$t", t));
        foreach (var a in aliases.Distinct(StringComparer.OrdinalIgnoreCase))
            Db.Exec(c, "INSERT OR IGNORE INTO aliases(source_id,alias) VALUES($s,$a)", ("$s", sourceId), ("$a", a));
        tx.Commit();
    }

    /// <summary>Resolves link targets to sources by note file name, title or alias (Obsidian shortest-path semantics).</summary>
    public int ResolveLinks()
    {
        using var c = Db.Open();
        return ResolveWikilinks(c) + ResolveRelativeMarkdownLinks(c);
    }

    /// <summary>
    /// Markdown links such as <c>[README](../README.md)</c> or <c>[spec](docs/SRS%20v2.pdf#page=3)</c> are relative to the note
    /// that contains them. Before 2026-12-06 they were stored but never resolved, so the graph lacked every relationship a
    /// project README expresses this way. Only files Mindora knows are matched; nothing is guessed.
    /// </summary>
    private static int ResolveRelativeMarkdownLinks(SqliteConnection c)
    {
        var byPath = Db.Query(c, "SELECT id, path FROM sources WHERE path IS NOT NULL AND status NOT IN ('Missing','Deleted') ORDER BY (linked_to_source_id IS NOT NULL)",
                r => (Id: r.GetInt64(0), Path: r.GetString(1)))
            .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var rows = Db.Query(c, "SELECT l.id, l.target, s.path FROM links l JOIN sources s ON s.id=l.from_source_id WHERE l.kind='mdlink' AND s.path IS NOT NULL",
            r => (Id: r.GetInt64(0), Target: r.GetString(1), From: r.GetString(2)));
        var n = 0;
        using var tx = c.BeginTransaction();
        foreach (var (id, target, from) in rows)
        {
            long? resolved = null;
            var t = target.Split('#', 2)[0].Split('?', 2)[0].Trim().Trim('<', '>');
            if (t.Length > 0 && !t.Contains(':'))
            {
                try
                {
                    var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(from)!, Uri.UnescapeDataString(t).Replace('/', Path.DirectorySeparatorChar)));
                    if (byPath.TryGetValue(full, out var sid)) resolved = sid;
                    else if (!Path.HasExtension(full) && byPath.TryGetValue(full + ".md", out var sid2)) resolved = sid2;
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            n += Db.Exec(c, "UPDATE links SET target_source_id=$t WHERE id=$id AND target_source_id IS NOT $t", ("$t", resolved), ("$id", id));
        }
        tx.Commit();
        return n;
    }

    private static int ResolveWikilinks(SqliteConnection c)
    {
        return Db.Exec(c, """
            UPDATE links SET target_source_id = (
              SELECT s.id FROM sources s
              WHERE s.path IS NOT NULL AND s.status NOT IN ('Missing','Deleted') AND (
                    (s.kind IN ('VaultNote','GeneratedNote') AND (
                         lower(s.title) = lower(links.target)
                      OR lower(replace(s.path, '\', '/')) LIKE '%/' || lower(links.target) || '.md'
                      OR s.id IN (SELECT source_id FROM aliases WHERE alias = links.target)))
                 OR lower(replace(s.path, '\', '/')) LIKE '%/' || lower(links.target))
              ORDER BY (s.linked_to_source_id IS NOT NULL), length(s.path) LIMIT 1)
            WHERE kind IN ('wikilink','embed')
            """);
    }

    /// <summary>Sources connected to the given ones by links (both directions) or shared tags.</summary>
    public List<(long SourceId, string Via)> Neighbors(IReadOnlyCollection<long> sourceIds, int limit = 30)
    {
        if (sourceIds.Count == 0) return [];
        var inList = string.Join(",", sourceIds);
        using var c = Db.Open();
        return Db.Query(c, $"""
            SELECT target_source_id, 'link' FROM links WHERE from_source_id IN ({inList}) AND target_source_id IS NOT NULL
            UNION SELECT from_source_id, 'backlink' FROM links WHERE target_source_id IN ({inList})
            UNION SELECT t2.source_id, 'tag:' || t2.tag FROM tags t1 JOIN tags t2 ON t1.tag = t2.tag AND t2.source_id <> t1.source_id
                  WHERE t1.source_id IN ({inList}) AND (SELECT COUNT(*) FROM tags t3 WHERE t3.tag = t1.tag) <= 25
            LIMIT $l
            """, r => (r.GetInt64(0), r.GetString(1)), ("$l", limit)).Where(x => !sourceIds.Contains(x.Item1)).ToList();
    }

    public List<(string From, string Target)> BrokenLinks(int limit = 500)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT s.path, l.target FROM links l JOIN sources s ON s.id=l.from_source_id WHERE l.kind IN ('wikilink','embed') AND l.target_source_id IS NULL AND l.target <> '' LIMIT $l",
            r => (r.IsDBNull(0) ? "" : r.GetString(0), r.GetString(1)), ("$l", limit));
    }

    public List<long> SourcesWithTag(string tag, int limit = 20)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT t.source_id FROM tags t JOIN sources s ON s.id=t.source_id WHERE t.tag=$t AND s.linked_to_source_id IS NULL LIMIT $l",
            r => r.GetInt64(0), ("$t", tag), ("$l", limit));
    }

    /// <summary>
    /// The owner's personal records: CVs, résumés and profiles. With <paramref name="ownerName"/> set, a record counts only
    /// when its text names the owner; without it, only records outside project folders count (a project may hold someone
    /// else's CV, for example a client portfolio). Mindora's own generated notes are never personal records.
    /// </summary>
    public List<long> PersonalRecordSources(string? ownerName)
    {
        using var c = Db.Open();
        var candidates = Db.Query(c, """
            SELECT id, identity, title FROM sources
            WHERE kind IN ('Document','VaultNote') AND linked_to_source_id IS NULL AND status IN ('Chunked','Indexed','Published')
            """, r => (Id: r.GetInt64(0), Identity: r.GetString(1), Title: r.GetString(2)))
            .Where(s => Core.Retrieval.PersonalVocabulary.LooksLikePersonalRecord(s.Identity) || Core.Retrieval.PersonalVocabulary.LooksLikePersonalRecord(s.Title))
            .ToList();
        if (string.IsNullOrWhiteSpace(ownerName))
            return candidates.Where(s => !Core.Retrieval.PersonalVocabulary.InProjectFolder(s.Identity)).Select(s => s.Id).ToList();
        return candidates.Where(s => Db.Scalar<long>(c, "SELECT COUNT(*) FROM chunks WHERE source_id=$s AND instr(lower(text), lower($n)) > 0",
            ("$s", s.Id), ("$n", ownerName.Trim())) > 0).Select(s => s.Id).ToList();
    }

    public bool TitleOrAliasMentioned(string query)
    {
        using var c = Db.Open();
        return Db.Scalar<long>(c, """
            SELECT COUNT(*) FROM (SELECT title AS n FROM sources WHERE length(title) >= 4 AND linked_to_source_id IS NULL
                                  UNION SELECT alias FROM aliases WHERE length(alias) >= 4
                                  -- project folder names (Projects/<name>/...) are personal entities too
                                  UNION SELECT substr(rest, 1, instr(rest, '/') - 1) FROM (SELECT substr(identity, 15) AS rest FROM sources WHERE identity LIKE 'file:projects/%/%')
                                  WHERE instr(rest, '/') > 4)
            WHERE instr(lower($q), lower(n)) > 0
            """, ("$q", query)) > 0;
    }

    public List<long> SourcesWithTitleLike(string term, int limit = 10)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id FROM sources WHERE linked_to_source_id IS NULL AND (title LIKE '%' || $t || '%' OR id IN (SELECT source_id FROM aliases WHERE alias LIKE '%' || $t || '%')) LIMIT $l",
            r => r.GetInt64(0), ("$t", term), ("$l", limit));
    }

    // ---------------------------------------------------------------- dedup index
    public IDedupIndex DedupIndex() => new SqliteDedupIndex(this);

    private sealed class SqliteDedupIndex(Store store) : IDedupIndex
    {
        private SourceSnapshot Snap(SourceRow s) => new(s.Id, s.Identity, s.ContentHash, s.Fingerprint, s.SimHash, s.Title, () => Fingerprints.StripFrontmatter(store.GetRawText(s.Id) ?? ""));

        public SourceSnapshot? FindByIdentity(string identity) => store.GetSourceByIdentity(identity) is { } s ? Snap(s) : null;

        public IEnumerable<SourceSnapshot> FindByContentHash(string h)
        {
            using var c = store.Db.Open();
            return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE content_hash=$h AND linked_to_source_id IS NULL AND status NOT IN ('Missing','Failed') ORDER BY id", MapSource, ("$h", h)).Select(Snap).ToList();
        }

        public IEnumerable<SourceSnapshot> FindByFingerprint(string f)
        {
            using var c = store.Db.Open();
            return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE fingerprint=$f AND linked_to_source_id IS NULL AND status NOT IN ('Missing','Failed') ORDER BY id", MapSource, ("$f", f)).Select(Snap).ToList();
        }

        public IEnumerable<SourceSnapshot> NearDuplicateCandidates(ulong simHash, string title, string identity)
        {
            using var c = store.Db.Open();
            // Personal-scale registry: pre-filter in memory by SimHash distance or related titles, closest first.
            var all = Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE linked_to_source_id IS NULL AND status NOT IN ('Missing','Failed','Unsupported','Skipped') AND identity<>$i", MapSource, ("$i", identity));
            bool TitleRelated(string t) => title.Length > 2 && t.Length > 2 &&
                (t.Contains(title, StringComparison.OrdinalIgnoreCase) || title.Contains(t, StringComparison.OrdinalIgnoreCase));
            return all.Select(s => (s, d: Fingerprints.HammingDistance(s.SimHash, simHash)))
                .Where(x => x.d <= 24 || TitleRelated(x.s.Title))
                .OrderBy(x => x.d).Take(25).Select(x => Snap(x.s)).ToList();
        }
    }

    // ---------------------------------------------------------------- jobs (durable queue)
    public bool Enqueue(string kind, string dedupeKey, object payload, TimeSpan? delay = null)
    {
        using var c = Db.Open();
        var now = Db.Now();
        var when = delay is null ? now : DateTime.UtcNow.Add(delay.Value).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        // Re-enqueueing a finished job resets it; a pending/running job is left alone (idempotent).
        var n = Db.Exec(c, """
            INSERT INTO jobs(kind,dedupe_key,payload_json,status,attempts,next_attempt_at,created_at,updated_at)
            VALUES($k,$d,$p,'pending',0,$w,$now,$now)
            ON CONFLICT(dedupe_key) DO UPDATE SET status='pending', attempts=0, payload_json=excluded.payload_json, next_attempt_at=excluded.next_attempt_at, last_error=NULL, updated_at=excluded.updated_at
            WHERE jobs.status IN ('done','failed')
            """, ("$k", kind), ("$d", dedupeKey), ("$p", JsonSerializer.Serialize(payload)), ("$w", when), ("$now", now));
        return n > 0;
    }

    /// <summary>Atomically claims the next ready job with a lease.</summary>
    public JobRow? ClaimNext(string owner, TimeSpan lease, string? kind = null)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = Db.Now();
        var row = Db.Query(c, """
            SELECT id,kind,dedupe_key,payload_json,status,attempts,last_error FROM jobs
            WHERE status='pending' AND next_attempt_at <= $now AND ($k IS NULL OR kind=$k) ORDER BY next_attempt_at, id LIMIT 1
            """, r => new JobRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6)),
            ("$now", now), ("$k", kind)).FirstOrDefault();
        if (row is null) { tx.Commit(); return null; }
        Db.Exec(c, "UPDATE jobs SET status='running', attempts=attempts+1, lease_owner=$o, lease_expires_at=$e, updated_at=$now WHERE id=$id AND status='pending'",
            ("$o", owner), ("$e", DateTime.UtcNow.Add(lease).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")), ("$now", now), ("$id", row.Id));
        tx.Commit();
        return row with { Status = "running", Attempts = row.Attempts + 1 };
    }

    public void CompleteJob(long id, string owner)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE jobs SET status='done', lease_owner=NULL, lease_expires_at=NULL, updated_at=$now WHERE id=$id AND lease_owner=$o",
            ("$now", Db.Now()), ("$id", id), ("$o", owner));
    }

    public void FailJob(long id, string owner, string error, int maxAttempts)
    {
        using var c = Db.Open();
        var attempts = Db.Scalar<int>(c, "SELECT attempts FROM jobs WHERE id=$id", ("$id", id));
        var terminal = attempts >= maxAttempts;
        var backoff = TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(3, attempts)));
        Db.Exec(c, "UPDATE jobs SET status=$s, last_error=$e, next_attempt_at=$n, lease_owner=NULL, lease_expires_at=NULL, updated_at=$now WHERE id=$id AND lease_owner=$o",
            ("$s", terminal ? "failed" : "pending"), ("$e", error.Length > 2000 ? error[..2000] : error),
            ("$n", DateTime.UtcNow.Add(backoff).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")), ("$now", Db.Now()), ("$id", id), ("$o", owner));
    }

    /// <summary>Returns jobs whose lease expired (crashed worker) or that belong to a dead owner to the queue.</summary>
    public int RecoverJobs(string? deadOwnerOtherThan = null)
    {
        using var c = Db.Open();
        return Db.Exec(c, """
            UPDATE jobs SET status='pending', lease_owner=NULL, lease_expires_at=NULL, updated_at=$now
            WHERE status='running' AND (lease_expires_at < $now OR ($me IS NOT NULL AND lease_owner <> $me))
            """, ("$now", Db.Now()), ("$me", deadOwnerOtherThan));
    }

    public Dictionary<string, int> JobCounts()
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT status, COUNT(*) FROM jobs GROUP BY status", r => (r.GetString(0), r.GetInt32(1))).ToDictionary(x => x.Item1, x => x.Item2);
    }

    public List<JobRow> FailedJobs(int limit = 50)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id,kind,dedupe_key,payload_json,status,attempts,last_error FROM jobs WHERE status='failed' ORDER BY id DESC LIMIT $l",
            r => new JobRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6)), ("$l", limit));
    }

    // ---------------------------------------------------------------- settings
    public string? GetSetting(string key)
    {
        using var c = Db.Open();
        return Db.Scalar<string>(c, "SELECT value FROM settings WHERE key=$k", ("$k", key));
    }

    public void SetSetting(string key, string value)
    {
        using var c = Db.Open();
        Db.Exec(c, "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));
    }

    // ---------------------------------------------------------------- stats
    public Dictionary<string, long> Stats()
    {
        using var c = Db.Open();
        var d = new Dictionary<string, long>();
        foreach (var (k, sql) in new[]
                 {
                     ("sources", "SELECT COUNT(*) FROM sources"),
                     ("sources_linked_duplicates", "SELECT COUNT(*) FROM sources WHERE linked_to_source_id IS NOT NULL"),
                     ("sources_failed", "SELECT COUNT(*) FROM sources WHERE status='Failed'"),
                     ("chunks", "SELECT COUNT(*) FROM chunks"),
                     ("vectors_synced", "SELECT COUNT(*) FROM vector_sync"),
                     ("embeddings_cached", "SELECT COUNT(*) FROM embeddings"),
                     ("links", "SELECT COUNT(*) FROM links"),
                     ("captures", "SELECT COUNT(*) FROM captures"),
                     ("conversations", "SELECT COUNT(*) FROM conversations"),
                     ("artifacts", "SELECT COUNT(*) FROM artifacts"),
                     ("proposals_pending", "SELECT COUNT(*) FROM proposals WHERE status='pending'"),
                     ("dedup_decisions", "SELECT COUNT(*) FROM dedup_decisions"),
                     ("audit_events", "SELECT COUNT(*) FROM audit")
                 })
            d[k] = Db.Scalar<long>(c, sql);
        foreach (var (kind, n) in Db.Query(c, "SELECT kind, COUNT(*) FROM sources GROUP BY kind", r => (r.GetString(0), r.GetInt64(1))))
            d["sources_" + kind] = n;
        return d;
    }
}
