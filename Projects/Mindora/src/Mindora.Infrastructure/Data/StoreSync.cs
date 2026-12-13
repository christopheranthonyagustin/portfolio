using System.Text.Json;
using System.Text.Json.Nodes;
using Mindora.Core.Model;

namespace Mindora.Infrastructure.Data;

public sealed record ArtifactRow(long Id, string Kind, string CanonicalKey, string Title, string NotePath, string ContentHash, string Fingerprint, string Status, string? StatusReason);

public sealed record PathChange(long SourceId, string OldIdentity, string? OldPath, string NewIdentity, string? NewPath, string Reason, string At);

public sealed record KnowledgeFlag(long Id, string Subject, string Kind, string Detail, string CreatedAt);

/// <summary>Source-registry operations for continuous synchronization: lifecycle timestamps, relocation, artifacts and flags.</summary>
public sealed partial class Store
{
    private const string ArtifactCols = "id,kind,canonical_key,title,note_path,content_hash,fingerprint,status,status_reason";

    private static ArtifactRow MapArtifact(Microsoft.Data.Sqlite.SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8));

    /// <summary>Records that these sources were present during a scan (last successful scan time).</summary>
    public void MarkSeen(IEnumerable<string> identities)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = Db.Now();
        foreach (var i in identities) Db.Exec(c, "UPDATE sources SET last_seen_at=$now WHERE identity=$i", ("$now", now), ("$i", i));
        tx.Commit();
    }

    public void SetFileCreated(long id, DateTime createdUtc)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE sources SET file_created_at=$t WHERE id=$id", ("$t", createdUtc.ToString("o")), ("$id", id));
    }

    public string? MissingSince(long id)
    {
        using var c = Db.Open();
        return Db.Scalar<string>(c, "SELECT missing_since FROM sources WHERE id=$id", ("$id", id));
    }

    /// <summary>Registered file sources that vanished from their path (or are missing/deleted) and carry exactly this content.</summary>
    public List<SourceRow> RelocationCandidates(string contentHash, long size)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE content_hash=$h AND size_bytes=$s AND path IS NOT NULL AND kind<>'ConversationTurn' ORDER BY id",
            MapSource, ("$h", contentHash), ("$s", size))
            .Where(s => s.Status is SourceStatus.Missing or SourceStatus.Deleted || !File.Exists(s.Path)).ToList();
    }

    /// <summary>Vanished notes carrying this Mindora id (a generated note the user moved and edited).</summary>
    public List<SourceRow> VanishedByMindoraId(string mindoraId)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE mindora_id=$m AND path IS NOT NULL ORDER BY id", MapSource, ("$m", mindoraId))
            .Where(s => s.Status is SourceStatus.Missing or SourceStatus.Deleted || !File.Exists(s.Path)).ToList();
    }

    public SourceRow? SourceByMindoraId(string mindoraId)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {SourceCols} FROM sources WHERE mindora_id=$m AND status NOT IN ('Missing','Deleted') ORDER BY id DESC", MapSource, ("$m", mindoraId)).FirstOrDefault();
    }

    /// <summary>
    /// Moves a registered source to a new path and identity, keeping its id (and therefore its chunks, vectors, versions,
    /// graph edges and history). Chunk provenance is rewritten to the new location. Atomic.
    /// </summary>
    public void Relocate(long id, string newIdentity, string newPath, string reason)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var (oldIdentity, oldPath) = Db.Query(c, "SELECT identity, path FROM sources WHERE id=$id", r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)), ("$id", id)).Single();
        // Another row may already hold the new identity (e.g. registered as a failed copy): fold it into this one.
        var clash = Db.Scalar<long?>(c, "SELECT id FROM sources WHERE identity=$i AND id<>$id", ("$i", newIdentity), ("$id", id));
        if (clash is { } other)
        {
            Db.Exec(c, "UPDATE sources SET linked_to_source_id=NULL WHERE linked_to_source_id=$o", ("$o", other));
            foreach (var cid in Db.Query(c, "SELECT id FROM chunks WHERE source_id=$o", r => r.GetInt64(0), ("$o", other)))
                Db.Exec(c, "DELETE FROM chunks_fts WHERE rowid=$id", ("$id", cid));
            Db.Exec(c, "DELETE FROM sources WHERE id=$o", ("$o", other));
        }
        Db.Exec(c, "UPDATE sources SET identity=$i, uri=$i, path=$p, updated_at=$now, last_seen_at=$now WHERE id=$id",
            ("$i", newIdentity), ("$p", newPath), ("$now", Db.Now()), ("$id", id));
        foreach (var (cid, prov) in Db.Query(c, "SELECT id, provenance_json FROM chunks WHERE source_id=$id", r => (r.GetInt64(0), r.GetString(1)), ("$id", id)))
        {
            var node = JsonNode.Parse(prov) as JsonObject ?? new JsonObject();
            node["SourceUri"] = newIdentity;
            node["FilePath"] = newPath;
            Db.Exec(c, "UPDATE chunks SET provenance_json=$p WHERE id=$cid", ("$p", node.ToJsonString()), ("$cid", cid));
        }
        Db.Exec(c, "UPDATE artifact_sources SET source_ref=$n WHERE source_ref=$o", ("$n", newIdentity), ("$o", oldIdentity));
        Db.Exec(c, "INSERT INTO source_paths(source_id,old_identity,old_path,new_identity,new_path,reason,at) VALUES($id,$oi,$op,$ni,$np,$r,$now)",
            ("$id", id), ("$oi", oldIdentity), ("$op", oldPath), ("$ni", newIdentity), ("$np", newPath), ("$r", reason), ("$now", Db.Now()));
        Audit(c, "source.relocated", newIdentity, new { id, from = oldIdentity, reason }, tx);
        tx.Commit();
    }

    public List<PathChange> PathHistory(long? sourceId = null, int limit = 200)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT source_id,old_identity,old_path,new_identity,new_path,reason,at FROM source_paths WHERE ($s IS NULL OR source_id=$s) ORDER BY id DESC LIMIT $l",
            r => new PathChange(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6)),
            ("$s", sourceId), ("$l", limit));
    }

    /// <summary>Removes stored content of a source past its retention period. Metadata, path history and audit stay.</summary>
    public void PurgeContent(long id)
    {
        using var c = Db.Open();
        Db.Exec(c, "DELETE FROM source_text WHERE source_id=$id; DELETE FROM source_versions WHERE source_id=$id;", ("$id", id));
    }

    /// <summary>Chunked sources whose every chunk already has a current vector become Indexed.</summary>
    public int MarkFullyIndexed(string model)
    {
        using var c = Db.Open();
        return Db.Exec(c, """
            UPDATE sources SET status='Indexed', last_indexed_at=$now, updated_at=$now
            WHERE status='Chunked' AND NOT EXISTS (
              SELECT 1 FROM chunks ch LEFT JOIN vector_sync v ON v.chunk_id=ch.id
              WHERE ch.source_id=sources.id AND (v.chunk_id IS NULL OR v.chunk_hash<>ch.chunk_hash OR v.model<>$m))
            """, ("$now", Db.Now()), ("$m", model));
    }

    // ---------------------------------------------------------------- artifacts (knowledge records)
    public ArtifactRow? GetArtifactByKey(string key)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {ArtifactCols} FROM artifacts WHERE canonical_key=$k", MapArtifact, ("$k", key)).FirstOrDefault();
    }

    public ArtifactRow? GetArtifactByNotePath(string rel)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {ArtifactCols} FROM artifacts WHERE lower(note_path)=lower($p)", MapArtifact, ("$p", rel)).FirstOrDefault();
    }

    public List<ArtifactRow> ListArtifacts(string? status = null)
    {
        using var c = Db.Open();
        return Db.Query(c, $"SELECT {ArtifactCols} FROM artifacts WHERE ($s IS NULL OR status=$s) ORDER BY id", MapArtifact, ("$s", status));
    }

    /// <summary>Knowledge records that list this source as (one of) their sources.</summary>
    public List<ArtifactRow> ArtifactsDependingOn(string sourceRef)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT a.id,a.kind,a.canonical_key,a.title,a.note_path,a.content_hash,a.fingerprint,a.status,a.status_reason FROM artifacts a JOIN artifact_sources x ON x.artifact_id=a.id WHERE x.source_ref=$r",
            MapArtifact, ("$r", sourceRef));
    }

    public List<string> ArtifactSourceRefs(long artifactId)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT source_ref FROM artifact_sources WHERE artifact_id=$a", r => r.GetString(0), ("$a", artifactId));
    }

    public void SetArtifactStatus(long id, string status, string? reason)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE artifacts SET status=$s, status_reason=$r, updated_at=$now WHERE id=$id", ("$s", status), ("$r", reason), ("$now", Db.Now()), ("$id", id));
    }

    public void SetArtifactPath(long id, string notePath)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE artifacts SET note_path=$p, updated_at=$now WHERE id=$id", ("$p", notePath), ("$now", Db.Now()), ("$id", id));
    }

    /// <summary>Records the content Mindora itself last wrote to a generated note (so its own edits are not mistaken for yours).</summary>
    public void SetArtifactContentHash(long id, string contentHash)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE artifacts SET content_hash=$h, updated_at=$now WHERE id=$id", ("$h", contentHash), ("$now", Db.Now()), ("$id", id));
    }

    public void UpsertArtifact(string key, string kind, string title, string path, string hash, string fingerprint, string status = "current")
    {
        using var c = Db.Open();
        Db.Exec(c, """
            INSERT INTO artifacts(kind,canonical_key,title,note_path,content_hash,fingerprint,evidence_status,created_at,updated_at,status)
            VALUES($k,$key,$t,$p,$h,$f,'AiGeneratedSuggestion',$now,$now,$st)
            ON CONFLICT(canonical_key) DO UPDATE SET kind=excluded.kind, title=excluded.title, note_path=excluded.note_path, content_hash=excluded.content_hash,
              fingerprint=excluded.fingerprint, status=excluded.status, status_reason=NULL, updated_at=excluded.updated_at
            """, ("$k", kind), ("$key", key), ("$t", title), ("$p", path), ("$h", hash), ("$f", fingerprint), ("$st", status), ("$now", Db.Now()));
    }

    public void AddArtifactSource(long artifactId, string sourceRef, string role)
    {
        using var c = Db.Open();
        Db.Exec(c, "INSERT OR IGNORE INTO artifact_sources(artifact_id,source_ref,role,added_at) VALUES($a,$s,$r,$now)", ("$a", artifactId), ("$s", sourceRef), ("$r", role), ("$now", Db.Now()));
    }

    // ---------------------------------------------------------------- flags
    public void Flag(string subject, string kind, string detail)
    {
        using var c = Db.Open();
        Db.Exec(c, """
            INSERT INTO knowledge_flags(subject,kind,detail,created_at) VALUES($s,$k,$d,$now)
            ON CONFLICT(subject,kind) DO UPDATE SET detail=excluded.detail, resolved_at=NULL
            """, ("$s", subject), ("$k", kind), ("$d", detail), ("$now", Db.Now()));
    }

    public void ResolveFlags(string subject, string? kind = null)
    {
        using var c = Db.Open();
        Db.Exec(c, "UPDATE knowledge_flags SET resolved_at=$now WHERE subject=$s AND ($k IS NULL OR kind=$k) AND resolved_at IS NULL", ("$now", Db.Now()), ("$s", subject), ("$k", kind));
    }

    public List<KnowledgeFlag> OpenFlags(int limit = 500)
    {
        using var c = Db.Open();
        return Db.Query(c, "SELECT id,subject,kind,detail,created_at FROM knowledge_flags WHERE resolved_at IS NULL ORDER BY id LIMIT $l",
            r => new KnowledgeFlag(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)), ("$l", limit));
    }

    // ---------------------------------------------------------------- consistency queries (health report)
    public long Count(string sql, params (string, object?)[] args)
    {
        using var c = Db.Open();
        return Db.Scalar<long>(c, sql, args);
    }

    public List<T> Rows<T>(string sql, Func<Microsoft.Data.Sqlite.SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var c = Db.Open();
        return Db.Query(c, sql, map, args);
    }

    public static string Json(object o) => JsonSerializer.Serialize(o);
}
