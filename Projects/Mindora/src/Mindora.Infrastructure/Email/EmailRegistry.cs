using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mindora.Core.Text;
using Mindora.Core.Email;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Email;

public sealed record EmailIntakeResult(string MessageId, string Outcome, long? Id, string? Error = null);

public sealed record EmailRow(long Id, string Provider, string AccountId, string MessageId, string? ThreadId, string ContentHash, string Status, string Stage,
    string PayloadJson, string? SecurityVerdict, string? Category, string? Subcategory, string? ClassificationState, string? LabelStatus, string? DraftStatus,
    string? AttachmentStatus, string? IngestStatus, long? DuplicateOf, int RetryCount, int MaxRetries, bool? ReplyRequired);

public sealed record EmailAction(long Id, long EmailId, string Kind, string IdempotencyKey, string PayloadJson, int Attempts);

/// <summary>
/// The authoritative processing registry for mail that n8n delivers (Email Intelligence 1.1). One row per message identity
/// (provider + account + provider message id). Every stage result is stored, so a retry runs only unfinished stages, and the
/// account checkpoint advances in the same transaction that stores the batch (never before durable capture).
/// </summary>
public sealed class EmailRegistry(Store store)
{
    /// <summary>Retry delays after a retryable failure: 1 min, 5 min, 15 min, 1 h, then every 4 h until the limit (dead letter).</summary>
    public static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4)];
    private static readonly string[] Terminal = ["INGESTED", "SKIPPED", "DEAD_LETTER", "REVIEW_REQUIRED"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Ts(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static string Hash(EmailMessage m) =>
        Fingerprints.Sha256(((m.From?.Address ?? "").ToLowerInvariant() + "\n" + (m.Subject ?? "").Trim() + "\n" + EmailRules.CleanBody(m.Text)).Replace("\r\n", "\n"));

    public void EnsureAccount(SqliteConnection c, string accountId, string provider)
    {
        Db.Exec(c, """
            INSERT INTO email_accounts(account_id,provider,created_at,updated_at) VALUES($a,$p,$now,$now)
            ON CONFLICT(account_id) DO NOTHING
            """, ("$a", accountId), ("$p", provider), ("$now", Db.Now()));
        var existing = Db.Scalar<string>(c, "SELECT provider FROM email_accounts WHERE account_id=$a", ("$a", accountId));
        if (existing != provider) throw new ArgumentException($"account {accountId} belongs to provider {existing}, not {provider}");
    }

    /// <summary>
    /// Stores a batch atomically. Already known identities are "duplicate" (nothing changes); a message whose content equals
    /// another stored message (same mail in two accounts) is stored and marked so it is not ingested twice. The checkpoint, if
    /// given, advances in the same transaction, and only forward.
    /// </summary>
    public (List<EmailIntakeResult> Results, bool CheckpointAdvanced) Intake(string accountId, string provider, IReadOnlyList<EmailMessage> messages, string? checkpointAt, string? cursor)
    {
        var results = new List<EmailIntakeResult>();
        var accepted = new List<long>();
        var advanced = false;
        using (var c = store.Db.Open())
        using (var tx = c.BeginTransaction(deferred: false))
        {
            EnsureAccount(c, accountId, provider);
            if (Db.Scalar<long>(c, "SELECT enabled FROM email_accounts WHERE account_id=$a", ("$a", accountId)) == 0)
                throw new InvalidOperationException($"account {accountId} is disabled in Mindora");
            foreach (var m in messages)
            {
                if (string.IsNullOrWhiteSpace(m.MessageId)) { results.Add(new(m.MessageId, "rejected", null, "messageId is required")); continue; }
                if (!string.Equals(m.AccountId, accountId, StringComparison.Ordinal) || !string.Equals(m.Provider, provider, StringComparison.Ordinal))
                { results.Add(new(m.MessageId, "rejected", null, "message belongs to another account or provider")); continue; }
                var hash = Hash(m);
                var now = Db.Now();
                var dupOf = Db.Query(c, "SELECT id FROM email_messages WHERE content_hash=$h AND NOT (provider=$p AND account_id=$a AND message_id=$m) ORDER BY id LIMIT 1",
                    r => r.GetInt64(0), ("$h", hash), ("$p", provider), ("$a", accountId), ("$m", m.MessageId)).Select(x => (long?)x).FirstOrDefault();
                var n = Db.Exec(c, """
                    INSERT INTO email_messages(provider,account_id,message_id,thread_id,content_hash,source_received_at,discovered_at,sender,subject,payload_json,
                        current_status,current_stage,duplicate_of,created_at,updated_at)
                    VALUES($p,$a,$m,$t,$h,$r,$now,$s,$sub,$j,'DELIVERED_TO_MINDORA','security',$d,$now,$now)
                    ON CONFLICT(provider,account_id,message_id) DO NOTHING
                    """, ("$p", provider), ("$a", accountId), ("$m", m.MessageId), ("$t", m.ThreadId), ("$h", hash), ("$r", m.ReceivedAt), ("$now", now),
                    ("$s", m.From?.Address), ("$sub", m.Subject), ("$j", JsonSerializer.Serialize(m, Json)), ("$d", dupOf));
                var id = Db.Scalar<long>(c, "SELECT id FROM email_messages WHERE provider=$p AND account_id=$a AND message_id=$m", ("$p", provider), ("$a", accountId), ("$m", m.MessageId));
                if (n == 0) { results.Add(new(m.MessageId, "duplicate", id)); continue; }
                Event(c, id, "intake", "DELIVERED_TO_MINDORA", dupOf is null ? null : $"same content as email {dupOf}");
                results.Add(new(m.MessageId, dupOf is null ? "accepted" : "accepted_content_duplicate", id));
                accepted.Add(id);
            }
            if (checkpointAt is not null && results.All(r => r.Outcome != "rejected"))
                advanced = Db.Exec(c, """
                    UPDATE email_accounts SET checkpoint_at=$c, checkpoint_cursor=COALESCE($k, checkpoint_cursor), last_sync_at=$now, last_sync_status='ok', health='OK', updated_at=$now
                    WHERE account_id=$a AND (checkpoint_at IS NULL OR checkpoint_at < $c)
                    """, ("$c", checkpointAt), ("$k", cursor), ("$now", Db.Now()), ("$a", accountId)) > 0;
            tx.Commit();
        }
        foreach (var id in accepted) Schedule(id, 0, null);
        return (results, advanced);
    }

    /// <summary>Queues processing of a message in the durable job queue (the key is unique per attempt, so a running job can queue its own retry).</summary>
    public void Schedule(long id, int attempt, TimeSpan? delay, string reason = "run") =>
        store.Enqueue("email.process", $"email:{id}:{reason}:{attempt}:{(delay is null ? 0 : DateTime.UtcNow.Ticks)}", new { emailId = id }, delay);

    public EmailRow? Get(long id)
    {
        using var c = store.Db.Open();
        return Db.Query(c, """
            SELECT id,provider,account_id,message_id,thread_id,content_hash,current_status,current_stage,payload_json,security_verdict,category,subcategory,
                   classification_state,label_status,draft_status,attachment_status,ingest_status,duplicate_of,retry_count,maximum_retry_count,reply_required
            FROM email_messages WHERE id=$id
            """, r => new EmailRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), r.GetString(8), S(r, 9), S(r, 10), S(r, 11), S(r, 12), S(r, 13), S(r, 14), S(r, 15), S(r, 16), r.IsDBNull(17) ? null : r.GetInt64(17),
                r.GetInt32(18), r.GetInt32(19), r.IsDBNull(20) ? null : r.GetInt64(20) == 1), ("$id", id)).FirstOrDefault();
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    }

    /// <summary>Takes a processing lease; false when another worker holds a live lease or the message is finished.</summary>
    public bool TryLease(long id, string owner, TimeSpan lease)
    {
        using var c = store.Db.Open();
        return Db.Exec(c, $"""
            UPDATE email_messages SET lease_owner=$o, lease_expires_at=$e, last_attempt_at=$now, updated_at=$now
            WHERE id=$id AND current_status NOT IN ({string.Join(",", Terminal.Select(t => "'" + t + "'"))})
              AND (lease_owner IS NULL OR lease_expires_at < $now OR lease_owner=$o)
            """, ("$o", owner), ("$e", Ts(DateTime.UtcNow.Add(lease))), ("$now", Db.Now()), ("$id", id)) > 0;
    }

    public void ReleaseLease(long id, string owner)
    {
        using var c = store.Db.Open();
        Db.Exec(c, "UPDATE email_messages SET lease_owner=NULL, lease_expires_at=NULL WHERE id=$id AND lease_owner=$o", ("$id", id), ("$o", owner));
    }

    /// <summary>Stores a stage result and the new status in one statement, with an event.</summary>
    public void Update(long id, string status, string stage, IReadOnlyDictionary<string, object?> fields, string? detail = null)
    {
        var allowed = new HashSet<string> { "security_verdict", "security_reasons", "category", "subcategory", "classification_state", "identity", "priority",
            "action_required", "reply_required", "deadline", "label_status", "draft_status", "attachment_status", "ingest_status", "ingest_note_path", "completed_at",
            "retry_count", "next_retry_at", "last_error_code", "last_error_message" };
        if (fields.Keys.FirstOrDefault(k => !allowed.Contains(k)) is { } bad) throw new ArgumentException("unknown email field " + bad);
        using var c = store.Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var set = string.Join(", ", fields.Keys.Select(k => $"{k}=${k}"));
        var args = fields.Select(kv => ("$" + kv.Key, kv.Value is bool b ? (b ? 1 : 0) : kv.Value)).Append(("$s", status)).Append(("$g", stage)).Append(("$now", Db.Now())).Append(("$id", id)).ToArray();
        Db.Exec(c, $"UPDATE email_messages SET current_status=$s, current_stage=$g, updated_at=$now{(set.Length > 0 ? ", " + set : "")} WHERE id=$id", args!);
        Event(c, id, stage, status, detail);
        tx.Commit();
    }

    /// <summary>
    /// A failed stage: retryable failures wait 1 min, 5 min, 15 min, 1 h, 4 h ... and become DEAD_LETTER after the limit;
    /// permanent ones go to REVIEW_REQUIRED at once. Completed stages are kept either way.
    /// </summary>
    public string Fail(long id, string stage, string code, string message, bool permanent)
    {
        var row = Get(id) ?? throw new ArgumentException("no email " + id);
        var retries = row.RetryCount + 1;
        var status = permanent ? "REVIEW_REQUIRED" : retries >= row.MaxRetries ? "DEAD_LETTER" : "FAILED_RETRYABLE";
        var delay = Backoff[Math.Min(retries - 1, Backoff.Length - 1)];
        var jitter = TimeSpan.FromSeconds(Random.Shared.Next(0, 15));
        Update(id, status, stage, new Dictionary<string, object?>
        {
            ["retry_count"] = retries, ["last_error_code"] = code, ["last_error_message"] = message.Length > 1000 ? message[..1000] : message,
            ["next_retry_at"] = status == "FAILED_RETRYABLE" ? Ts(DateTime.UtcNow.Add(delay + jitter)) : null,
        }, $"{code}: {message}");
        if (status == "FAILED_RETRYABLE") Schedule(id, retries, delay + jitter, "retry");
        return status;
    }

    /// <summary>A dependency is down (Mindora service, Ollama): wait and check again; this does not count as a failed attempt.</summary>
    public void Wait(long id, string status, string stage, string reason, TimeSpan delay)
    {
        Update(id, status, stage, new Dictionary<string, object?> { ["next_retry_at"] = Ts(DateTime.UtcNow.Add(delay)) }, reason);
        Schedule(id, 0, delay, "wait");
    }

    /// <summary>Manual reprocessing (dead letter, review, failed): finished stages stay; the rest runs again with a fresh retry budget.</summary>
    public bool Reprocess(long id, bool resetSecurity = false)
    {
        using (var c = store.Db.Open())
        {
            var n = Db.Exec(c, $"""
                UPDATE email_messages SET current_status='DELIVERED_TO_MINDORA', retry_count=0, next_retry_at=NULL, completed_at=NULL, lease_owner=NULL, lease_expires_at=NULL,
                    {(resetSecurity ? "security_verdict='Legitimate', security_reasons='cleared by the owner', attachment_status='recorded', category=NULL, subcategory=NULL, classification_state=NULL, label_status=NULL, ingest_status=NULL, " : "")}updated_at=$now WHERE id=$id
                """, ("$now", Db.Now()), ("$id", id));
            if (n == 0) return false;
            Event(c, id, "manual", "DELIVERED_TO_MINDORA", "manual reprocessing" + (resetSecurity ? " (security review cleared by the owner)" : ""));
        }
        Schedule(id, 0, null, "manual");
        return true;
    }

    /// <summary>
    /// Start-up and periodic recovery: expired leases (a crash or power loss mid-stage) are released, and every unfinished
    /// message whose retry time has come (or that never got a job, e.g. power lost between commit and enqueue) is queued.
    /// </summary>
    public (int LeasesRecovered, int Queued) Recover()
    {
        int leases;
        List<long> due;
        using (var c = store.Db.Open())
        {
            var now = Db.Now();
            leases = Db.Exec(c, "UPDATE email_messages SET lease_owner=NULL, lease_expires_at=NULL, updated_at=$now WHERE lease_owner IS NOT NULL AND lease_expires_at < $now", ("$now", now));
            due = Db.Query(c, $"""
                SELECT e.id FROM email_messages e
                WHERE e.current_status NOT IN ({string.Join(",", Terminal.Select(t => "'" + t + "'"))}) AND e.current_status <> 'PENDING_LABEL_SYNC'
                  AND (e.next_retry_at IS NULL OR e.next_retry_at <= $now) AND e.lease_owner IS NULL
                  AND NOT EXISTS (SELECT 1 FROM jobs j WHERE j.kind='email.process' AND j.status IN ('pending','running') AND json_extract(j.payload_json,'$.emailId')=e.id)
                """, r => r.GetInt64(0), ("$now", now));
        }
        foreach (var id in due) Schedule(id, 0, null, "recover");
        return (leases, due.Count);
    }

    // ---------------------------------------------------------------- provider actions (labels, drafts) for n8n

    public bool AddAction(long emailId, string kind, string key, object payload)
    {
        using var c = store.Db.Open();
        return Db.Exec(c, """
            INSERT INTO email_actions(email_id,kind,idempotency_key,payload_json,status,created_at,updated_at) VALUES($e,$k,$i,$p,'pending',$now,$now)
            ON CONFLICT(idempotency_key) DO NOTHING
            """, ("$e", emailId), ("$k", kind), ("$i", key), ("$p", JsonSerializer.Serialize(payload, Json)), ("$now", Db.Now())) > 0;
    }

    /// <summary>Claims pending (or expired claimed) actions for n8n; a claim lasts 10 minutes, then the action is offered again.</summary>
    public List<EmailAction> ClaimActions(string kind, int limit, string? accountId = null)
    {
        using var c = store.Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = Db.Now();
        var rows = Db.Query(c, """
            SELECT id,email_id,kind,idempotency_key,payload_json,attempts FROM email_actions
            WHERE kind=$k AND (status='pending' OR (status='claimed' AND claimed_until < $now))
              AND ($a IS NULL OR email_id IN (SELECT id FROM email_messages WHERE account_id=$a)) ORDER BY id LIMIT $l
            """, r => new EmailAction(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5)), ("$k", kind), ("$now", now), ("$l", limit), ("$a", accountId));
        foreach (var a in rows)
            Db.Exec(c, "UPDATE email_actions SET status='claimed', attempts=attempts+1, claimed_until=$u, updated_at=$now WHERE id=$id",
                ("$u", Ts(DateTime.UtcNow.AddMinutes(10))), ("$now", now), ("$id", a.Id));
        tx.Commit();
        return rows;
    }

    /// <summary>n8n reports an action's result. Reporting "done" twice is harmless; the provider result of the first report is kept.</summary>
    public string CompleteAction(long actionId, bool ok, string? providerResult, string? error)
    {
        long emailId; string kind; int attempts;
        using (var c = store.Db.Open())
        {
            var row = Db.Query(c, "SELECT email_id, kind, status, attempts FROM email_actions WHERE id=$id", r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3)), ("$id", actionId)).FirstOrDefault();
            if (row == default) return "unknown";
            (emailId, kind, attempts) = (row.Item1, row.Item2, row.Item4);
            if (row.Item3 == "done") return "already_done";
            var status = ok ? "done" : attempts >= 8 ? "failed" : "pending";
            Db.Exec(c, "UPDATE email_actions SET status=$s, provider_result=COALESCE(provider_result,$r), last_error=$e, claimed_until=NULL, updated_at=$now WHERE id=$id",
                ("$s", status), ("$r", providerResult), ("$e", error), ("$now", Db.Now()), ("$id", actionId));
            if (!ok) { Event(c, emailId, kind, status == "failed" ? "ACTION_FAILED" : "ACTION_RETRY", error); return status; }
        }
        var e = Get(emailId)!;
        if (kind == "label")
        {
            var final = e.IngestStatus == "done" ? "INGESTED" : "SKIPPED";
            var waiting = e.Status == "PENDING_LABEL_SYNC";
            Update(emailId, waiting ? final : e.Status, waiting ? "complete" : e.Stage, new Dictionary<string, object?>
            {
                ["label_status"] = "done", ["completed_at"] = waiting ? Db.Now() : null,
            }, "label applied: " + providerResult);
        }
        else Update(emailId, e.Status, e.Stage, new Dictionary<string, object?> { ["draft_status"] = "created" }, "draft saved (never sent): " + providerResult);
        return "done";
    }

    // ---------------------------------------------------------------- accounts and status

    public object Checkpoint(string accountId, int overlapDays)
    {
        using var c = store.Db.Open();
        var row = Db.Query(c, "SELECT provider, enabled, checkpoint_at, checkpoint_cursor, health FROM email_accounts WHERE account_id=$a",
            r => new { provider = r.GetString(0), enabled = r.GetInt64(1) == 1, checkpointAt = r.IsDBNull(2) ? null : r.GetString(2), cursor = r.IsDBNull(3) ? null : r.GetString(3), health = r.GetString(4) },
            ("$a", accountId)).FirstOrDefault();
        var since = row?.checkpointAt is { } cp && DateTime.TryParse(cp, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var t)
            ? Ts(t.AddDays(-overlapDays)) : null;
        return new { accountId, known = row is not null, row?.provider, enabled = row?.enabled ?? true, row?.checkpointAt, row?.cursor, row?.health, listSince = since };
    }

    public void SyncResult(string accountId, string provider, string status, string? error)
    {
        using var c = store.Db.Open();
        EnsureAccount(c, accountId, provider);
        var health = status switch { "ok" => "OK", "auth_required" => "AUTHENTICATION_REQUIRED", "rate_limited" => "RATE_LIMITED", _ => "FAILED" };
        Db.Exec(c, "UPDATE email_accounts SET last_sync_status=$s, health=$h, updated_at=$now WHERE account_id=$a",
            ("$s", status + (error is null ? "" : ": " + (error.Length > 300 ? error[..300] : error))), ("$h", health), ("$now", Db.Now()), ("$a", accountId));
    }

    public object Status()
    {
        using var c = store.Db.Open();
        var byStatus = Db.Query(c, "SELECT current_status, COUNT(*) FROM email_messages GROUP BY current_status", r => (r.GetString(0), r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);
        var oldest = Db.Query(c, $"SELECT MIN(discovered_at) FROM email_messages WHERE current_status NOT IN ({string.Join(",", Terminal.Select(t => "'" + t + "'"))})", r => r.IsDBNull(0) ? null : r.GetString(0)).FirstOrDefault();
        var accounts = Db.Query(c, "SELECT account_id, provider, enabled, checkpoint_at, last_sync_at, last_sync_status, health FROM email_accounts ORDER BY account_id",
            r => new { account = r.GetString(0), provider = r.GetString(1), enabled = r.GetInt64(2) == 1, checkpoint = r.IsDBNull(3) ? null : r.GetString(3),
                lastSync = r.IsDBNull(4) ? null : r.GetString(4), lastSyncStatus = r.IsDBNull(5) ? null : r.GetString(5), health = r.GetString(6) });
        var actions = Db.Query(c, "SELECT kind || ':' || status, COUNT(*) FROM email_actions GROUP BY kind, status", r => (r.GetString(0), r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);
        var dead = Db.Query(c, "SELECT id, account_id, message_id, current_stage, last_error_code, last_error_message FROM email_messages WHERE current_status='DEAD_LETTER' ORDER BY id DESC LIMIT 20",
            r => new { id = r.GetInt64(0), account = r.GetString(1), messageId = r.GetString(2), stage = r.GetString(3), code = r.IsDBNull(4) ? null : r.GetString(4), error = r.IsDBNull(5) ? null : r.GetString(5) });
        var pendingAttachments = Db.Scalar<long>(c, "SELECT COUNT(*) FROM email_messages WHERE attachment_status IN ('review','pending')");
        var pendingIngest = Db.Scalar<long>(c, "SELECT COUNT(*) FROM email_messages WHERE ingest_status IS NULL AND current_status NOT IN ('SKIPPED','REVIEW_REQUIRED','DEAD_LETTER')");
        return new { byStatus, total = byStatus.Values.Sum(), oldestUnfinished = oldest, accounts, actions, deadLetters = dead, pendingAttachments, pendingIngest };
    }

    private static void Event(SqliteConnection c, long id, string stage, string status, string? detail) =>
        Db.Exec(c, "INSERT INTO email_events(email_id,at,stage,status,detail) VALUES($e,$now,$g,$s,$d)", ("$e", id), ("$now", Db.Now()), ("$g", stage), ("$s", status), ("$d", detail));
}
