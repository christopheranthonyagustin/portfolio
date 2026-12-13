using System.Text.Json;
using Mindora.Core;
using Mindora.Core.Conversations;
using Mindora.Core.Knowledge;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Knowledge;

public sealed record ExtractionResult(string SourceRef, string Outcome, int Calls, int Candidates, int Accepted, int Rejected, int ParseErrors,
    IReadOnlyList<ReconcileOutcome> Records, IReadOnlyList<Rejection> Rejections);

public sealed record NightlyResult(int Merged, int Flagged, int StagesChanged);

/// <summary>
/// The knowledge.extract job: extracts candidate facts from a settled conversation with the local model, keeps those that
/// pass <see cref="FactValidator"/>, and reconciles them into records. Each run is recorded in extraction_runs with the
/// extractor version and a hash of the turns, so an unchanged conversation is not processed again.
/// Also the nightly reconcile: merges records that turned out to be the same (same name or alias, or bge-m3 similarity
/// at or above the merge threshold, and no conflicting attribute) and recomputes all skill stages.
/// </summary>
public sealed class KnowledgeService(Store store, CaptureService captures, KnowledgeExtractor extractor, KnowledgeReconciler reconciler,
    IChatModel chat, MindoraOptions options)
{
    public static string SourceRef(string provider, string conversationId) => $"conv:{provider}:{conversationId}";

    public async Task<ExtractionResult> ExtractConversationAsync(string provider, string conversationId, CancellationToken ct, bool force = false)
    {
        var sourceRef = SourceRef(provider, conversationId);
        var rows = captures.CurrentTurns(provider, conversationId);
        if (rows.Count == 0) return new(sourceRef, "no-turns", 0, 0, 0, 0, 0, [], []);
        var turns = rows.Select(r => new SourceTurn(r.Index, r.Role, TurnText.Normalize(r.Text))).ToList();
        var hash = Fingerprints.Sha256(string.Join("\n\u0001", turns.Select(t => $"{t.Index}|{t.Role}|{t.Text}")));
        var model = string.IsNullOrWhiteSpace(options.Knowledge.ExtractionModel) ? chat.Model : options.Knowledge.ExtractionModel;

        using (var c = store.Db.Open())
            if (!force && Db.Scalar<long?>(c, "SELECT id FROM extraction_runs WHERE source_ref=$s AND source_hash=$h AND extractor_version=$v AND outcome='ok' LIMIT 1",
                ("$s", sourceRef), ("$h", hash), ("$v", KnowledgeExtractor.Version)) is not null)
                return new(sourceRef, "unchanged", 0, 0, 0, 0, 0, [], []);

        if (string.IsNullOrWhiteSpace(model) || !await chat.IsAvailableAsync(ct))
            return new(sourceRef, "no-model", 0, 0, 0, 0, 0, [], []);

        long runId;
        using (var c = store.Db.Open())
            runId = Db.Scalar<long>(c, "INSERT INTO extraction_runs(source_ref,source_hash,extractor_version,model,started_at) VALUES($s,$h,$v,$m,$now) RETURNING id",
                ("$s", sourceRef), ("$h", hash), ("$v", KnowledgeExtractor.Version), ("$m", model), ("$now", Db.Now()));
        try
        {
            var (candidates, calls, errors) = await extractor.ExtractAsync(turns, ct);
            var (accepted, rejected) = FactValidator.Validate(candidates, turns);
            var at = rows.ToDictionary(r => (r.Index, r.Role), r => r.CapturedAt);
            var outcomes = await reconciler.ApplyAsync(accepted, f => new EvidenceSource(
                $"{sourceRef}:{f.TurnIndex}:{f.Speaker}", "turn", provider, conversationId, f.TurnIndex,
                at.TryGetValue((f.TurnIndex, f.Speaker), out var when) ? when : Db.Now(), sourceRef), runId, ct);
            using var c = store.Db.Open();
            Db.Exec(c, "UPDATE extraction_runs SET finished_at=$now, outcome='ok', candidates=$cand, accepted=$a, rejected=$r, detail_json=$d WHERE id=$id",
                ("$now", Db.Now()), ("$cand", candidates.Count), ("$a", accepted.Count), ("$r", rejected.Count),
                ("$d", JsonSerializer.Serialize(new { calls, parse_errors = errors, rejections = rejected.GroupBy(x => x.Reason).ToDictionary(g => g.Key, g => g.Count()) })), ("$id", runId));
            store.Audit("knowledge.extracted", sourceRef, new { candidates = candidates.Count, accepted = accepted.Count, rejected = rejected.Count, calls, parse_errors = errors });
            return new(sourceRef, "ok", calls, candidates.Count, accepted.Count, rejected.Count, errors, outcomes, rejected);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            using var c = store.Db.Open();
            Db.Exec(c, "UPDATE extraction_runs SET finished_at=$now, outcome='failed', detail_json=$d WHERE id=$id",
                ("$now", Db.Now()), ("$d", JsonSerializer.Serialize(new { error = e.Message })), ("$id", runId));
            throw;
        }
    }

    // ---------------------------------------------------------------- documents and external records

    /// <summary>Kinds of source whose text is extracted: documents and the owner's notes, never Mindora's own generated notes.</summary>
    private static bool Extractable(SourceRow s) =>
        s.Kind is Core.Model.SourceKind.Document or Core.Model.SourceKind.VaultNote
        && s.Status is Core.Model.SourceStatus.Chunked or Core.Model.SourceStatus.Indexed or Core.Model.SourceStatus.Published
        && s.LinkedToSourceId is null;

    /// <summary>
    /// The same extraction as for conversations, for one indexed document or note (a CV, a certificate, an external record
    /// sent by n8n). The text is split into "document" parts; the validator and the reconciler are the same. On the
    /// owner's own record (CV, certificate) a fact needs no first person; on any other document it does. A certificate
    /// is a third-party record: a skill it names reaches "Achievement verified". An unchanged document is not processed again.
    /// </summary>
    public async Task<ExtractionResult> ExtractSourceAsync(long sourceId, CancellationToken ct, bool force = false)
    {
        var s = store.GetSource(sourceId);
        if (s is null || !Extractable(s)) return new(s?.Identity ?? $"source:{sourceId}", "not-extractable", 0, 0, 0, 0, 0, [], []);
        var sourceRef = s.Identity;
        var raw = store.GetRawText(sourceId) ?? "";
        string? occurred = null;
        var aiAssistantTranscript = false;
        if (s.Kind == Core.Model.SourceKind.VaultNote)
        {
            var note = Core.Obsidian.ObsidianParser.Parse(raw);
            raw = note.Body;
            aiAssistantTranscript = note.Frontmatter.TryGetValue("source", out var source) &&
                string.Equals(source?.ToString(), "ai-assistant", StringComparison.OrdinalIgnoreCase);
            occurred = note.Frontmatter.TryGetValue("occurred_at", out var oc) ? oc?.ToString() : note.Frontmatter.TryGetValue("date", out var dt) ? dt?.ToString() : null;
        }
        var partLimit = Math.Max(800, options.Knowledge.WindowChars - 300);
        var turns = aiAssistantTranscript ? AiAssistantTranscriptTurns(raw, partLimit) : DocumentTurns(raw, partLimit);
        if (turns.Count == 0) return new(sourceRef, "no-text", 0, 0, 0, 0, 0, [], []);
        var extractorVersion = aiAssistantTranscript ? KnowledgeExtractor.AiAssistantTranscriptVersion : KnowledgeExtractor.DocumentVersion;
        var hash = s.ContentHash;
        var model = string.IsNullOrWhiteSpace(options.Knowledge.ExtractionModel) ? chat.Model : options.Knowledge.ExtractionModel;
        using (var c = store.Db.Open())
            if (!force && Db.Scalar<long?>(c, "SELECT id FROM extraction_runs WHERE source_ref=$s AND source_hash=$h AND extractor_version=$v AND outcome='ok' LIMIT 1",
                ("$s", sourceRef), ("$h", hash), ("$v", extractorVersion)) is not null)
                return new(sourceRef, "unchanged", 0, 0, 0, 0, 0, [], []);
        if (string.IsNullOrWhiteSpace(model) || !await chat.IsAvailableAsync(ct))
            return new(sourceRef, "no-model", 0, 0, 0, 0, 0, [], []);

        var owners = Core.Retrieval.OwnerQuestions.IsOwnersDocument(s.Identity) || Core.Retrieval.OwnerQuestions.IsOwnersDocument(s.Title);
        var credential = Core.Retrieval.OwnerQuestions.IsCredentialDocument(s.Identity) || Core.Retrieval.OwnerQuestions.IsCredentialDocument(s.Title);
        var observed = NormalizeDate(occurred) ?? NormalizeDate(s.ModifiedAt) ?? Db.Now();
        long runId;
        using (var c = store.Db.Open())
            runId = Db.Scalar<long>(c, "INSERT INTO extraction_runs(source_ref,source_hash,extractor_version,model,started_at) VALUES($s,$h,$v,$m,$now) RETURNING id",
                ("$s", sourceRef), ("$h", hash), ("$v", extractorVersion), ("$m", model), ("$now", Db.Now()));
        try
        {
            var system = aiAssistantTranscript ? KnowledgeExtractor.AiAssistantTranscriptSystem : KnowledgeExtractor.DocumentSystem;
            var (candidates, calls, errors) = await extractor.ExtractAsync(turns, ct, system);
            var (accepted, rejected) = FactValidator.Validate(candidates, turns, ownersDocument: owners);
            var outcomes = await reconciler.ApplyAsync(accepted, f => new EvidenceSource(sourceRef, "file", null, null, f.TurnIndex, observed, sourceRef, credential), runId, ct);
            using var c = store.Db.Open();
            Db.Exec(c, "UPDATE extraction_runs SET finished_at=$now, outcome='ok', candidates=$cand, accepted=$a, rejected=$r, detail_json=$d WHERE id=$id",
                ("$now", Db.Now()), ("$cand", candidates.Count), ("$a", accepted.Count), ("$r", rejected.Count),
                ("$d", JsonSerializer.Serialize(new { calls, parse_errors = errors, owners_document = owners, credential, rejections = rejected.GroupBy(x => x.Reason).ToDictionary(g => g.Key, g => g.Count()) })), ("$id", runId));
            store.Audit("knowledge.extracted", sourceRef, new { candidates = candidates.Count, accepted = accepted.Count, rejected = rejected.Count, calls, parse_errors = errors });
            return new(sourceRef, "ok", calls, candidates.Count, accepted.Count, rejected.Count, errors, outcomes, rejected);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            using var c = store.Db.Open();
            Db.Exec(c, "UPDATE extraction_runs SET finished_at=$now, outcome='failed', detail_json=$d WHERE id=$id",
                ("$now", Db.Now()), ("$d", JsonSerializer.Serialize(new { error = e.Message })), ("$id", runId));
            throw;
        }
    }

    /// <summary>
    /// Indexed documents and notes with no successful extraction of their current content, oldest first. A document whose
    /// extraction failed twice for the same content is left out (it is listed in the audit) until its content changes.
    /// </summary>
    public List<long> PendingSources()
    {
        using var c = store.Db.Open();
        var done = Db.Query(c, "SELECT source_ref || '|' || source_hash FROM extraction_runs WHERE extractor_version=$v GROUP BY source_ref, source_hash HAVING SUM(outcome='ok') > 0 OR SUM(outcome='failed') >= 2",
            r => r.GetString(0), ("$v", KnowledgeExtractor.DocumentVersion)).ToHashSet();
        return store.ListSources().Where(Extractable).Where(s => !done.Contains(s.Identity + "|" + s.ContentHash)).OrderBy(s => s.Id).Select(s => s.Id).ToList();
    }

    /// <summary>Extracts up to <paramref name="max"/> pending documents; returns how many were processed and how many remain.</summary>
    public async Task<(int Processed, int Remaining)> ExtractPendingSourcesAsync(int max, CancellationToken ct)
    {
        var pending = PendingSources();
        var n = 0;
        foreach (var id in pending.Take(Math.Max(1, max)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await ExtractSourceAsync(id, ct);
                if (r.Outcome == "no-model") break;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Recorded as a failed run; one document never holds up the others.
                store.Audit("knowledge.extract.failed", store.GetSource(id)?.Identity, new { error = e.Message });
            }
            n++;
        }
        return (n, pending.Count - n);
    }

    /// <summary>A document's text as "document" parts of at most <paramref name="max"/> characters, split at paragraphs.</summary>
    public static List<SourceTurn> DocumentTurns(string text, int max)
    {
        var parts = new List<SourceTurn>();
        var sb = new System.Text.StringBuilder();
        void Flush() { if (sb.ToString().Trim() is { Length: > 0 } t) parts.Add(new SourceTurn(parts.Count, Speakers.Document, t)); sb.Clear(); }
        foreach (var para in text.Replace("\r\n", "\n").Split("\n\n"))
        {
            var p = para.Trim();
            if (p.Length == 0) continue;
            if (sb.Length > 0 && sb.Length + p.Length + 2 > max) Flush();
            for (var i = 0; i < p.Length; i += max)
            {
                if (p.Length > max) { Flush(); sb.Append(p.AsSpan(i, Math.Min(max, p.Length - i))); Flush(); }
                else { if (sb.Length > 0) sb.Append("\n\n"); sb.Append(p); }
            }
        }
        Flush();
        return parts;
    }

    /// <summary>Restores AI Assistant speaker boundaries from its normalized external-record transcript body.</summary>
    public static List<SourceTurn> AiAssistantTranscriptTurns(string text, int max)
    {
        var contentHeader = System.Text.RegularExpressions.Regex.Match(text, @"(?m)^## Content[ \t]*\r?$");
        if (!contentHeader.Success) return [];
        var bodyStart = contentHeader.Index + contentHeader.Length;
        if (bodyStart < text.Length && text[bodyStart] == '\n') bodyStart++;
        var body = text[bodyStart..];
        var endHeader = System.Text.RegularExpressions.Regex.Match(body, @"(?m)^## (?:Metadata|Attachments)[ \t]*\r?$");
        if (endHeader.Success) body = body[..endHeader.Index];

        var markers = System.Text.RegularExpressions.Regex.Matches(body,
            @"(?m)^\[(?<timestamp>[^\]\r\n]+)\]\s+\[(?<role>user|meeting-participant|assistant-suggestion|assistant-answer)(?:,\s*incomplete/interim)?\]\s+\((?<speaker>[^)\r\n]*)\)\r?\n",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var turns = new List<SourceTurn>();
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            var begin = marker.Index + marker.Length;
            var end = i + 1 < markers.Count ? markers[i + 1].Index : body.Length;
            var content = body[begin..end].Trim();
            if (content.Length == 0) continue;
            var sourceRole = marker.Groups["role"].Value;
            var role = sourceRole.Equals("user", StringComparison.OrdinalIgnoreCase) ? Speakers.User
                : sourceRole.Equals("meeting-participant", StringComparison.OrdinalIgnoreCase) ? Speakers.Participant
                : Speakers.Assistant;
            for (var offset = 0; offset < content.Length; offset += Math.Max(1, max))
                turns.Add(new(turns.Count, role, content.Substring(offset, Math.Min(Math.Max(1, max), content.Length - offset))));
        }
        return turns;
    }

    private static string? NormalizeDate(string? s) =>
        DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") : null;

    /// <summary>Nightly: merge late duplicates (never across a conflicting attribute) and recompute skill stages.</summary>
    public async Task<NightlyResult> NightlyAsync(CancellationToken ct)
    {
        int merged = 0, flagged = 0, stages = 0;
        foreach (var type in RecordTypes.All)
        {
            var records = reconciler.Active(type);
            var gone = new HashSet<long>();
            for (var i = 0; i < records.Count; i++)
            {
                if (gone.Contains(records[i].Id)) continue;
                for (var j = i + 1; j < records.Count; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (a, b) = (records[i], records[j]);
                    if (gone.Contains(b.Id)) continue;
                    var same = a.NameKey == b.NameKey || a.Aliases.Contains(b.NameKey) || b.Aliases.Contains(a.NameKey)
                        || (a.Embedding is not null && b.Embedding is not null && KnowledgeReconciler.Cosine(a.Embedding, b.Embedding) >= options.Knowledge.MergeSimilarity);
                    if (!same) continue;
                    var clash = a.State.Keys.Intersect(b.State.Keys).Where(k => FactValidator.NameKey(a.State[k]) != FactValidator.NameKey(b.State[k])).ToList();
                    if (clash.Count > 0)
                    {
                        store.Flag($"record:{a.Id}", $"merge-blocked:{b.Id}", $"'{a.Name}' and '{b.Name}' look like the same {type} but differ in {string.Join(", ", clash)}; not merged.");
                        flagged++;
                        continue;
                    }
                    Merge(a, b);
                    gone.Add(b.Id);
                    merged++;
                }
            }
        }
        foreach (var r in reconciler.Active(RecordTypes.Skill))
        {
            var before = r.Stage;
            var after = StageRules.Label(reconciler.RecomputeStage(r.Id));
            if (before != after) stages++;
        }
        store.Audit("knowledge.nightly", null, new { merged, flagged, stages_changed = stages });
        await Task.CompletedTask;
        return new(merged, flagged, stages);
    }

    /// <summary>Moves b's evidence, links and aliases to a (the older record) and marks b merged. Nothing is deleted.</summary>
    private void Merge(RecordRow a, RecordRow b)
    {
        using var c = store.Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = Db.Now();
        // Evidence already on a (same source and quote) stays on b; everything else moves.
        Db.Exec(c, """
            UPDATE record_evidence SET record_id=$a WHERE record_id=$b
              AND NOT EXISTS (SELECT 1 FROM record_evidence x WHERE x.record_id=$a AND x.source_ref=record_evidence.source_ref AND x.quote_hash=record_evidence.quote_hash)
            """, ("$a", a.Id), ("$b", b.Id));
        Db.Exec(c, "UPDATE OR IGNORE record_links SET from_id=$a WHERE from_id=$b", ("$a", a.Id), ("$b", b.Id));
        Db.Exec(c, "UPDATE OR IGNORE record_links SET to_id=$a WHERE to_id=$b", ("$a", a.Id), ("$b", b.Id));
        var aliases = a.Aliases.Union(b.Aliases).Append(b.NameKey).Where(k => k != a.NameKey).Distinct().ToList();
        var state = new Dictionary<string, string>(a.State);
        foreach (var (k, v) in b.State) state.TryAdd(k, v);
        Db.Exec(c, """
            UPDATE knowledge_records SET aliases_json=$al, state_json=$st, first_seen=MIN(first_seen,$f), last_seen=MAX(last_seen,$l), updated_at=$now WHERE id=$a
            """, ("$al", JsonSerializer.Serialize(aliases)), ("$st", JsonSerializer.Serialize(state)), ("$f", b.FirstSeen), ("$l", b.LastSeen), ("$now", now), ("$a", a.Id));
        Db.Exec(c, "UPDATE knowledge_records SET status='merged', merged_into=$a, updated_at=$now WHERE id=$b", ("$a", a.Id), ("$now", now), ("$b", b.Id));
        Db.Exec(c, "INSERT INTO record_events(record_id,at,kind,detail_json) VALUES($r,$now,'merged',$d)", ("$r", a.Id), ("$now", now), ("$d", JsonSerializer.Serialize(new { from = b.Id, name = b.Name })));
        Db.Exec(c, "INSERT INTO record_events(record_id,at,kind,detail_json) VALUES($r,$now,'merged-into',$d)", ("$r", b.Id), ("$now", now), ("$d", JsonSerializer.Serialize(new { into = a.Id, name = a.Name })));
        tx.Commit();
    }
}
