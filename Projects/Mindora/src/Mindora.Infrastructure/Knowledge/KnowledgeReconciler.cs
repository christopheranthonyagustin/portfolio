using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mindora.Core;
using Mindora.Core.Knowledge;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Knowledge;

/// <summary>Where a validated fact was found.</summary>
/// <param name="ThirdPartyRecord">The source is a certificate or another record issued by someone else about the owner.</param>
public sealed record EvidenceSource(string SourceRef, string SourceKind, string? Provider, string? ConversationId, int? TurnIndex, string ObservedAt, string Session,
    bool ThirdPartyRecord = false);

public sealed record RecordRow(long Id, string Type, string Name, string NameKey, List<string> Aliases, Dictionary<string, string> State, string? Stage,
    string FirstSeen, string LastSeen, string Status, float[]? Embedding);

public sealed record ReconcileOutcome(long RecordId, string Action, string? Detail = null);

/// <summary>
/// Joins validated facts to records. A fact matches a record of the same type by name, by alias, or by bge-m3 similarity of
/// the names (at or above Knowledge.MergeSimilarity). A match only adds evidence and moves first_seen/last_seen; nothing in
/// the record is overwritten. An attribute that differs from the record's value (two start dates for one job) is not
/// changed: the record gets a contradiction in the review queue, with both values. A name that is close but not close
/// enough (ReviewSimilarity..MergeSimilarity) becomes a new record, and the pair goes to the review queue as an uncertain
/// merge. Skill stages are recomputed from all evidence by <see cref="StageRules"/>; every change is a dated record event.
/// </summary>
public sealed class KnowledgeReconciler(Store store, IEmbeddingProvider embedder, MindoraOptions options)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<List<ReconcileOutcome>> ApplyAsync(IReadOnlyList<ValidatedFact> facts, Func<ValidatedFact, EvidenceSource> sourceOf, long? runId, CancellationToken ct)
    {
        var embedOk = await SafeAvailable(ct);
        var outcomes = new List<ReconcileOutcome>();
        foreach (var f in facts)
        {
            var src = sourceOf(f);
            var o = await ApplyOneAsync(f.Type, f.Name, f, src, runId, embedOk, ct);
            outcomes.Add(o);
            // Typed links, created only when the linked name is itself in the quote (validated the same way).
            if (f.Type == RecordTypes.Skill && f.Project is { } project && FactValidator.Grounded(project, f.Quote))
            {
                var p = await ApplyOneAsync(RecordTypes.Project, project, f with { Type = RecordTypes.Project, Name = project, NameKey = FactValidator.NameKey(project), Signal = Signals.Mention, Attributes = new Dictionary<string, string>() }, src, runId, embedOk, ct);
                Link(o.RecordId, p.RecordId, "used-in");
            }
            if (f.Attributes.TryGetValue("topic", out var topic) && f.Type == RecordTypes.Learning && FactValidator.Grounded(topic, f.Quote))
            {
                var t = await ApplyOneAsync(RecordTypes.Topic, topic, f with { Type = RecordTypes.Topic, Name = topic, NameKey = FactValidator.NameKey(topic), Attributes = new Dictionary<string, string>() }, src, runId, embedOk, ct);
                Link(o.RecordId, t.RecordId, "about");
            }
            if (f.Attributes.TryGetValue("skill", out var skill) && f.Type == RecordTypes.Certification && FactValidator.Grounded(skill, f.Quote))
            {
                // A certificate file proves the skill (stage "Achievement verified"); a chat or the owner's CV only mentions it.
                var signal = src.ThirdPartyRecord && src.SourceKind == "file" && f.Speaker == Speakers.Document ? Signals.Certificate : Signals.Mention;
                var s = await ApplyOneAsync(RecordTypes.Skill, skill, f with { Type = RecordTypes.Skill, Name = skill, NameKey = FactValidator.NameKey(skill), Signal = signal, Attributes = new Dictionary<string, string>() }, src, runId, embedOk, ct);
                Link(o.RecordId, s.RecordId, "proves");
            }
        }
        return outcomes;
    }

    private async Task<bool> SafeAvailable(CancellationToken ct)
    {
        try { return await embedder.IsAvailableAsync(ct); } catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    private async Task<ReconcileOutcome> ApplyOneAsync(string type, string name, ValidatedFact f, EvidenceSource src, long? runId, bool embedOk, CancellationToken ct)
    {
        var key = FactValidator.NameKey(name);
        var match = FindByName(type, key);
        string action;
        float[]? vector = null;
        (RecordRow Row, double Score)? near = null;
        if (match is null && embedOk && key.Length > 0)
        {
            vector = await EmbedAsync($"{type}: {name}", ct);
            if (vector is not null) near = Nearest(type, vector);
        }
        if (match is null && near is { } n && n.Score >= options.Knowledge.MergeSimilarity)
        {
            match = n.Row;
            AddAlias(match, name);
            Event(match.Id, "matched-by-similarity", new { name, score = Math.Round(n.Score, 3) });
        }
        if (match is null)
        {
            var id = Create(type, name, key, vector, src.ObservedAt);
            match = Get(id)!;
            action = "created";
            if (near is { } r && r.Score >= options.Knowledge.ReviewSimilarity)
            {
                store.Flag($"record:{id}", $"uncertain-merge:{r.Row.Id}",
                    $"'{name}' ({type}) may be the same as '{r.Row.Name}' (similarity {r.Score:0.000}); kept separate until you decide.");
                Event(id, "uncertain-merge", new { other = r.Row.Id, other_name = r.Row.Name, score = Math.Round(r.Score, 3) });
            }
        }
        else action = "matched";

        var evidenceId = AddEvidence(match.Id, f, src, runId);
        if (evidenceId is null) return new(match.Id, "duplicate-evidence");
        Touch(match, src.ObservedAt);
        var confidence = ReconciliationRules.Confidence(f.Speaker, f.QuoteRecovered);
        if (action == "created")
        {
            Entry(match.Id, null, ReconciliationKinds.New, null, null, Describe(name, f),
                $"First evidence of this {type}: a new record was created. No existing record was changed.", src.SourceRef, null, evidenceId, confidence);
            if (near is { } dup && dup.Score >= options.Knowledge.ReviewSimilarity)
                Entry(match.Id, dup.Row.Id, ReconciliationKinds.DuplicateCandidate, null, dup.Row.Name, name,
                    $"'{name}' may be the same {type} as '{dup.Row.Name}' (name similarity {dup.Score:0.000}). Both records are kept separately until you decide.",
                    src.SourceRef, FirstSource(dup.Row.Id), evidenceId, Math.Round(dup.Score, 3));
        }
        var (conflicts, entries) = MergeAttributes(match, f, src, evidenceId.Value, confidence);
        if (action == "matched" && entries == 0)
        {
            // New evidence for a known record that changes no attribute: an addition from another source, or a statement
            // that it no longer holds. The record keeps what it had either way.
            var obsolete = ReconciliationRules.SaysObsolete(f.Quote);
            if (obsolete || IsNewSourceFor(match.Id, src.Session, evidenceId.Value))
                Entry(match.Id, null, obsolete ? ReconciliationKinds.Obsolete : ReconciliationKinds.Additional, null, Describe(match.Name, null, Get(match.Id)!.State), Describe(name, f),
                    obsolete
                        ? "This source says the record may no longer hold. Nothing was removed or changed: the record and all its evidence stay as they are until you decide."
                        : "Another source supports this record. The evidence was added; nothing in the record was changed.",
                    src.SourceRef, FirstSource(match.Id, evidenceId.Value), evidenceId, confidence);
        }
        if (type == RecordTypes.Skill) RecomputeStage(match.Id);
        return new(match.Id, action, conflicts.Count > 0 ? "contradiction: " + string.Join(", ", conflicts) : null);
    }

    // ---------------------------------------------------------------- reconciliation entries

    private static string Describe(string name, ValidatedFact? f, IReadOnlyDictionary<string, string>? state = null)
    {
        var attrs = f?.Attributes ?? state ?? new Dictionary<string, string>();
        var text = name + (attrs.Count == 0 ? "" : " (" + string.Join("; ", attrs.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}: {kv.Value}")) + ")");
        return f is null ? text : text + $" | \"{f.Quote}\"";
    }

    /// <summary>
    /// Writes one reconciliation entry. It records what the new evidence did; it never changes or removes the record,
    /// the earlier evidence or the earlier value. The note for it is written by <see cref="RecordRenderer"/>.
    /// </summary>
    private void Entry(long recordId, long? relatedId, string kind, string? attribute, string? previous, string? now, string explanation,
        string sourceRef, string? previousSourceRef, long? evidenceId, double confidence)
    {
        using var c = store.Db.Open();
        Db.Exec(c, """
            INSERT INTO reconciliation_entries(record_id,related_record_id,kind,attribute,previous_info,new_info,explanation,source_ref,previous_source_ref,evidence_id,verification,confidence,created_at)
            VALUES($r,$rel,$k,$a,$p,$n,$e,$s,$ps,$ev,$v,$c,$now)
            """, ("$r", recordId), ("$rel", relatedId), ("$k", kind), ("$a", attribute), ("$p", previous), ("$n", now), ("$e", explanation),
            ("$s", sourceRef), ("$ps", previousSourceRef), ("$ev", evidenceId), ("$v", ReconciliationRules.Verification(kind)), ("$c", confidence), ("$now", Db.Now()));
        Event(c, recordId, "reconciliation", new { kind, attribute, source = sourceRef });
    }

    /// <summary>True when no earlier evidence of the record comes from this session (conversation or file).</summary>
    private bool IsNewSourceFor(long recordId, string session, long evidenceId)
    {
        using var c = store.Db.Open();
        return Db.Scalar<long>(c, "SELECT COUNT(*) FROM record_evidence WHERE record_id=$r AND id<>$e AND (source_ref=$s OR source_ref LIKE $s || ':%')",
            ("$r", recordId), ("$e", evidenceId), ("$s", session)) == 0;
    }

    private string? FirstSource(long recordId, long? exceptEvidence = null)
    {
        using var c = store.Db.Open();
        return Db.Scalar<string?>(c, "SELECT source_ref FROM record_evidence WHERE record_id=$r AND id<>$e ORDER BY observed_at, id LIMIT 1", ("$r", recordId), ("$e", exceptEvidence ?? -1));
    }

    /// <summary>The source of the evidence that first gave this attribute its recorded value.</summary>
    private string? SourceOfAttribute(long recordId, string attribute)
    {
        using var c = store.Db.Open();
        return Db.Scalar<string?>(c, "SELECT json_extract(detail_json,'$.source') FROM record_events WHERE record_id=$r AND kind='updated' AND json_extract(detail_json,'$.attribute')=$a ORDER BY id LIMIT 1",
            ("$r", recordId), ("$a", attribute)) ?? FirstSource(recordId);
    }

    public sealed record EntryRow(long Id, long RecordId, long? RelatedRecordId, string Kind, string? Attribute, string? PreviousInfo, string? NewInfo,
        string Explanation, string SourceRef, string? PreviousSourceRef, long? EvidenceId, string Verification, double? Confidence, string? NotePath, string CreatedAt);

    public static List<EntryRow> Entries(Store store, long? recordId = null)
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT id,record_id,related_record_id,kind,attribute,previous_info,new_info,explanation,source_ref,previous_source_ref,evidence_id,verification,confidence,note_path,created_at FROM reconciliation_entries WHERE ($r IS NULL OR record_id=$r) ORDER BY id",
            r => new EntryRow(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
                r.IsDBNull(10) ? null : r.GetInt64(10), r.GetString(11), r.IsDBNull(12) ? null : r.GetDouble(12), r.IsDBNull(13) ? null : r.GetString(13), r.GetString(14)), ("$r", recordId));
    }

    // ---------------------------------------------------------------- records

    public RecordRow? Get(long id)
    {
        using var c = store.Db.Open();
        return Query(c, "WHERE id=$id", ("$id", id)).FirstOrDefault();
    }

    public List<RecordRow> Active(string? type = null)
    {
        using var c = store.Db.Open();
        return Query(c, "WHERE status='active' AND ($t IS NULL OR type=$t) ORDER BY id", ("$t", type));
    }

    private static List<RecordRow> Query(SqliteConnection c, string where, params (string, object?)[] args) =>
        Db.Query(c, $"SELECT id,type,canonical_name,name_key,aliases_json,state_json,stage,first_seen,last_seen,status,name_embedding FROM knowledge_records {where}",
            r => new RecordRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                JsonSerializer.Deserialize<List<string>>(r.GetString(4)) ?? [], JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(5)) ?? [],
                r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9),
                r.IsDBNull(10) ? null : ToFloats((byte[])r.GetValue(10))), args);

    private RecordRow? FindByName(string type, string key)
    {
        using var c = store.Db.Open();
        var exact = Query(c, "WHERE status='active' AND type=$t AND name_key=$k", ("$t", type), ("$k", key)).FirstOrDefault();
        if (exact is not null) return exact;
        return Query(c, "WHERE status='active' AND type=$t AND EXISTS (SELECT 1 FROM json_each(aliases_json) a WHERE a.value=$k)", ("$t", type), ("$k", key)).FirstOrDefault();
    }

    private (RecordRow Row, double Score)? Nearest(string type, float[] v)
    {
        var best = Active(type).Where(r => r.Embedding is not null).Select(r => (Row: r, Score: Cosine(v, r.Embedding!))).OrderByDescending(x => x.Score).FirstOrDefault();
        return best.Row is null ? null : best;
    }

    private async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
    {
        try { return (await embedder.EmbedAsync([text], ct)).FirstOrDefault(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }
    }

    private long Create(string type, string name, string key, float[]? vector, string observedAt)
    {
        using var c = store.Db.Open();
        var now = Db.Now();
        var id = Db.Scalar<long>(c, """
            INSERT INTO knowledge_records(type,canonical_name,name_key,aliases_json,state_json,stage,first_seen,last_seen,status,name_embedding,created_at,updated_at)
            VALUES($t,$n,$k,'[]','{}',NULL,$o,$o,'active',$e,$now,$now) RETURNING id
            """, ("$t", type), ("$n", name), ("$k", key), ("$o", observedAt), ("$e", vector is null ? null : ToBytes(vector)), ("$now", now));
        Event(c, id, "created", new { name, type });
        return id;
    }

    private void AddAlias(RecordRow r, string name)
    {
        var key = FactValidator.NameKey(name);
        if (key == r.NameKey || r.Aliases.Contains(key)) return;
        r.Aliases.Add(key);
        using var c = store.Db.Open();
        Db.Exec(c, "UPDATE knowledge_records SET aliases_json=$a, updated_at=$now WHERE id=$id", ("$a", JsonSerializer.Serialize(r.Aliases)), ("$now", Db.Now()), ("$id", r.Id));
        Event(c, r.Id, "alias-added", new { alias = name });
    }

    private long? AddEvidence(long recordId, ValidatedFact f, EvidenceSource src, long? runId)
    {
        using var c = store.Db.Open();
        var id = Db.Scalar<long?>(c, """
            INSERT INTO record_evidence(record_id,source_ref,source_kind,provider,conversation_id,turn_index,quote,quote_hash,claim,speaker,signal,project,attributes_json,observed_at,extraction_run_id,created_at)
            VALUES($r,$s,$sk,$p,$c,$i,$q,$qh,$cl,$sp,$sg,$pr,$a,$o,$run,$now)
            ON CONFLICT(record_id,source_ref,quote_hash) DO NOTHING RETURNING id
            """, ("$r", recordId), ("$s", src.SourceRef), ("$sk", src.SourceKind), ("$p", src.Provider), ("$c", src.ConversationId), ("$i", src.TurnIndex),
            ("$q", f.Quote), ("$qh", Fingerprints.ContentFingerprint(f.Quote)), ("$cl", f.Claim), ("$sp", f.Speaker), ("$sg", f.Signal), ("$pr", f.Project),
            ("$a", JsonSerializer.Serialize(f.Attributes, Json)), ("$o", src.ObservedAt), ("$run", runId), ("$now", Db.Now()));
        if (id is not null) Event(c, recordId, "evidence-added", new { source = src.SourceRef, speaker = f.Speaker, signal = f.Signal });
        return id;
    }

    private void Touch(RecordRow r, string observedAt)
    {
        using var c = store.Db.Open();
        Db.Exec(c, """
            UPDATE knowledge_records SET first_seen=MIN(first_seen,$o), last_seen=MAX(last_seen,$o), updated_at=$now WHERE id=$id
            """, ("$o", observedAt), ("$now", Db.Now()), ("$id", r.Id));
    }

    /// <summary>
    /// New attributes are added; a different value for an existing one is a correction, an obsolescence or a conflict, and
    /// changes nothing: the recorded value stays, the new one is kept in the evidence and in a reconciliation entry.
    /// </summary>
    private (List<string> Conflicts, int Entries) MergeAttributes(RecordRow r, ValidatedFact f, EvidenceSource src, long evidenceId, double confidence)
    {
        var current = Get(r.Id)!.State;
        var conflicts = new List<string>();
        var changed = false;
        var entries = 0;
        bool isNew;
        using (var c0 = store.Db.Open())
            isNew = Db.Scalar<long>(c0, "SELECT COUNT(*) FROM record_evidence WHERE record_id=$r AND id<>$e", ("$r", r.Id), ("$e", evidenceId)) == 0;
        foreach (var (k, v) in f.Attributes)
        {
            if (!current.TryGetValue(k, out var old))
            {
                current[k] = v; changed = true;
                Event(r.Id, "updated", new { attribute = k, value = v, source = src.SourceRef });
                if (!isNew)
                {
                    var kind = ReconciliationRules.ForAddedAttribute(k, f.Quote);
                    Entry(r.Id, null, kind, k, null, v, kind switch
                    {
                        ReconciliationKinds.HistoricalUpdate => $"A later stage of this {r.Type} was recorded ({k}: {v}). Earlier values and evidence are kept.",
                        ReconciliationKinds.Obsolete => $"This source adds {k}: {v} and says the record may no longer hold. Nothing was removed; review it.",
                        _ => $"A new detail was added ({k}: {v}). Nothing that was already recorded changed."
                    }, src.SourceRef, FirstSource(r.Id, evidenceId), evidenceId, confidence);
                    entries++;
                }
                continue;
            }
            if (ReconciliationRules.SameValue(old, v)) continue;
            conflicts.Add(k);
            var what = ReconciliationRules.ForChangedValue(f.Quote);
            store.Flag($"record:{r.Id}", $"contradiction:{k}",
                $"{r.Type} '{r.Name}': {k} is '{old}' in the record but '{v}' in {src.SourceRef} (evidence {evidenceId}). Neither value was overwritten.");
            Event(r.Id, "contradiction-flagged", new { attribute = k, kept = old, other = v, source = src.SourceRef, evidence = evidenceId });
            Entry(r.Id, null, what, k, old, v, what switch
            {
                ReconciliationKinds.Correction => $"This source presents '{v}' as a correction of {k} '{old}'. The recorded value was not overwritten and the newer one is not assumed to be right: both are kept until you decide.",
                ReconciliationKinds.Obsolete => $"This source says {k} '{old}' no longer holds and gives '{v}'. Nothing was removed: both values are kept until you decide.",
                _ => $"Two sources disagree on {k}: '{old}' and '{v}'. Both are kept and both sources stay visible until you decide."
            }, src.SourceRef, SourceOfAttribute(r.Id, k), evidenceId, confidence);
            entries++;
        }
        if (changed)
        {
            using var c = store.Db.Open();
            Db.Exec(c, "UPDATE knowledge_records SET state_json=$s, updated_at=$now WHERE id=$id", ("$s", JsonSerializer.Serialize(current, Json)), ("$now", Db.Now()), ("$id", r.Id));
        }
        return (conflicts, entries);
    }

    /// <summary>Recomputes a skill's stage from all its evidence. The stage is raised or lowered only by evidence; a change is an event.</summary>
    public SkillStage RecomputeStage(long recordId)
    {
        using var c = store.Db.Open();
        var ev = Db.Query(c, "SELECT speaker, signal, source_kind, COALESCE(provider||':'||conversation_id, source_ref), project FROM record_evidence WHERE record_id=$id",
            r => new StageEvidence(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)), ("$id", recordId));
        var stage = StageRules.Compute(ev);
        var label = StageRules.Label(stage);
        var old = Db.Scalar<string?>(c, "SELECT stage FROM knowledge_records WHERE id=$id", ("$id", recordId));
        if (old == label) return stage;
        Db.Exec(c, "UPDATE knowledge_records SET stage=$s, updated_at=$now WHERE id=$id", ("$s", label), ("$now", Db.Now()), ("$id", recordId));
        Event(c, recordId, old is null ? "stage-set" : "stage-changed", new { from = old, to = label });
        return stage;
    }

    public void Link(long from, long to, string kind)
    {
        if (from == to) return;
        using var c = store.Db.Open();
        if (Db.Exec(c, "INSERT OR IGNORE INTO record_links(from_id,to_id,kind,created_at) VALUES($f,$t,$k,$now)", ("$f", from), ("$t", to), ("$k", kind), ("$now", Db.Now())) > 0)
            Event(c, from, "linked", new { to, kind });
    }

    public void Event(long recordId, string kind, object detail)
    {
        using var c = store.Db.Open();
        Event(c, recordId, kind, detail);
    }

    private static void Event(SqliteConnection c, long recordId, string kind, object detail) =>
        Db.Exec(c, "INSERT INTO record_events(record_id,at,kind,detail_json) VALUES($r,$a,$k,$d)", ("$r", recordId), ("$a", Db.Now()), ("$k", kind), ("$d", JsonSerializer.Serialize(detail, Json)));

    // ---------------------------------------------------------------- vectors

    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static byte[] ToBytes(float[] v) { var b = new byte[v.Length * 4]; Buffer.BlockCopy(v, 0, b, 0, b.Length); return b; }
    public static float[] ToFloats(byte[] b) { var v = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, v, 0, b.Length); return v; }
}
