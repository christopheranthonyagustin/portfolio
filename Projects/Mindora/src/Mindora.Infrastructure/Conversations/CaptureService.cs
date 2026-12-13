using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Conversations;

public sealed record CaptureResult(int Received, int Stored, int Duplicates, int Revised, int Incomplete, string? Error = null, int Unplaced = 0, int Moved = 0);

/// <summary>
/// Stores raw captured turns verbatim (separate from normalized knowledge), deduplicating repeated DOM events,
/// versioning regenerated/edited responses, and scheduling conversation normalization once it settles.
/// </summary>
public sealed class CaptureService(Store store, MindoraOptions options)
{
    private sealed class Counts { public int Stored, Dup, Revised, Incomplete, Unplaced, Moved; }

    public CaptureResult Receive(CapturePayload p)
    {
        var err = CaptureValidation.Validate(p);
        if (err is not null)
        {
            store.Audit("capture.rejected", p.Provider + ":" + p.ConversationId, new { reason = err });
            return new(p.Turns.Count, 0, 0, 0, 0, err);
        }
        var n = new Counts();
        using var c = store.Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = Db.Now();
        Db.Exec(c, """
            INSERT INTO conversations(provider,conversation_id,url,title,first_seen_at,last_activity_at,status)
            VALUES($p,$c,$u,$t,$now,$now,'open')
            ON CONFLICT(provider,conversation_id) DO UPDATE SET url=excluded.url, title=COALESCE(excluded.title, conversations.title)
            """, ("$p", p.Provider), ("$c", p.ConversationId), ("$u", p.Url), ("$t", p.Title), ("$now", now));

        // Turns with a page key are placed by the key and the visible order, never by the index the page gave them.
        var keyed = p.Turns.Where(t => t.Key is not null).ToList();
        var order = p.Order is { Count: > 0 } o && keyed.All(t => o.Contains(t.Key!)) ? o : keyed.OrderBy(t => t.Index).Select(t => t.Key!).ToList();
        var unplacedKeys = new List<string>();

        foreach (var t in p.Turns.Where(t => t.Key is null).OrderBy(t => t.Index).Concat(keyed.OrderBy(t => order.IndexOf(t.Key!))))
        {
            if (!t.Complete) { n.Incomplete++; continue; } // streaming responses are stored only when complete
            // Interface text that changes while the page is open (relative timestamps, button labels) is not part of the
            // turn: without this, an unchanged answer became a new version every minute ("2 minutes ago", "3 minutes ago").
            var text = TurnText.Normalize(t.Text);
            if (text.Length == 0 && t.Attachments.Count == 0 && (t.Media?.Count ?? 0) == 0) { n.Incomplete++; continue; }
            var hash = Fingerprints.ContentFingerprint(text);
            var mediaJson = JsonSerializer.Serialize(t.Media ?? []);
            if (t.Key is not null) { if (!ReceiveKeyed(c, p, t, text, hash, mediaJson, now, order, n)) unplacedKeys.Add(t.Key); }
            else ReceiveIndexed(c, p, t, text, hash, mediaJson, now, n);
        }
        if (n.Stored > 0)
            Db.Exec(c, "UPDATE conversations SET last_activity_at=$now, status='open' WHERE provider=$p AND conversation_id=$c", ("$now", now), ("$p", p.Provider), ("$c", p.ConversationId));
        Store.Audit(c, "capture.received", $"{p.Provider}:{p.ConversationId}", new
        {
            received = p.Turns.Count, stored = n.Stored, duplicates = n.Dup, revised = n.Revised, incomplete = n.Incomplete,
            unplaced = n.Unplaced, moved = n.Moved, browser = p.Browser
        });
        if (unplacedKeys.Count > 0)
            Store.Audit(c, "capture.unplaced", $"{p.Provider}:{p.ConversationId}", new { keys = unplacedKeys, reason = "no neighbouring message on the page is known yet; not stored rather than guessed" });
        tx.Commit();

        if (n.Stored > 0)
            store.Enqueue("conversation.settle", $"conv:{p.Provider}:{p.ConversationId}", new { provider = p.Provider, conversationId = p.ConversationId },
                TimeSpan.FromSeconds(options.Ingestion.ConversationSettleSeconds));
        return new(p.Turns.Count, n.Stored, n.Dup, n.Revised, n.Incomplete, null, n.Unplaced, n.Moved);
    }

    private static void ReceiveIndexed(SqliteConnection c, CapturePayload p, CapturedTurn t, string text, string hash, string mediaJson, string now, Counts n)
    {
        var baseKey = $"{p.Provider}|{p.ConversationId}|{t.Index}|{t.Role}";
        var latest = Current(c, p, "turn_index=$i AND role=$r", ("$i", t.Index), ("$r", t.Role));
        if (latest is { } same && same.SameAs(hash)) { FillReferences(c, same, mediaJson, t); n.Dup++; return; }
        if (latest is not null)
        {
            // The text at this position is a message that is already stored at another position: the page moved it (an older
            // signed-in ChatGPT capture numbered messages by page order). That is not a new version of this turn.
            var elsewhere = Db.Scalar<long?>(c, "SELECT id FROM captures WHERE provider=$p AND conversation_id=$c AND role=$r AND superseded_by IS NULL AND content_hash=$h AND turn_index<>$i LIMIT 1",
                ("$p", p.Provider), ("$c", p.ConversationId), ("$r", t.Role), ("$h", hash), ("$i", t.Index));
            if (elsewhere is not null) { n.Moved++; n.Dup++; return; }
        }
        // Same content previously captured under an earlier version of this turn? (e.g. toggling between regenerations)
        var key = latest is null ? baseKey : baseKey + "|" + hash[..16];
        if (Db.Scalar<long?>(c, "SELECT id FROM captures WHERE turn_key=$k", ("$k", key)) is not null) { n.Dup++; return; }
        Insert(c, p, t, t.Index, key, null, text, hash, mediaJson, now, latest?.Id, n);
    }

    /// <returns>False when the turn could not be placed (and was not stored).</returns>
    private static bool ReceiveKeyed(SqliteConnection c, CapturePayload p, CapturedTurn t, string text, string hash, string mediaJson, string now, List<string> order, Counts n)
    {
        var tref = t.Key!;
        var baseKey = $"{p.Provider}|{p.ConversationId}|ref:{tref}";
        var cur = Current(c, p, "turn_ref=$ref", ("$ref", tref));
        if (cur is { } known)
        {
            if (known.SameAs(hash)) { FillReferences(c, known, mediaJson, t); n.Dup++; return true; }
            var key = baseKey + "|" + hash[..16];
            if (Db.Scalar<long?>(c, "SELECT id FROM captures WHERE turn_key=$k", ("$k", key)) is not null) { n.Dup++; return true; }
            Insert(c, p, t, known.Index, key, tref, text, hash, mediaJson, now, known.Id, n);
            return true;
        }
        // A message stored before keys existed (same role and text, no key yet) takes the key: it is the same message.
        var legacy = Current(c, p, "turn_ref IS NULL AND role=$r AND content_hash=$h ORDER BY turn_index LIMIT 1", ("$r", t.Role), ("$h", hash));
        if (legacy is { } adopt)
        {
            Db.Exec(c, "UPDATE captures SET turn_ref=$ref WHERE id=$id", ("$ref", tref), ("$id", adopt.Id));
            FillReferences(c, adopt, mediaJson, t);
            n.Dup++;
            return true;
        }
        var index = Place(c, p, tref, order);
        if (index is null) { n.Unplaced++; return false; }
        var newKey = Db.Scalar<long?>(c, "SELECT id FROM captures WHERE turn_key=$k", ("$k", baseKey)) is null ? baseKey : baseKey + "|" + hash[..16];
        Insert(c, p, t, index.Value, newKey, tref, text, hash, mediaJson, now, null, n);
        return true;
    }

    /// <summary>
    /// Position for a message seen for the first time: right after the nearest earlier message on the page that is already
    /// stored, else right before the nearest later one (later turns move down one place). A conversation with no keyed
    /// message yet gets it at the end. When the conversation has keyed messages but none of the visible ones is known, the
    /// position cannot be read, so null: the message is not stored rather than put in a guessed place.
    /// </summary>
    private static int? Place(SqliteConnection c, CapturePayload p, string tref, List<string> order)
    {
        var known = Db.Query(c, "SELECT turn_ref, turn_index FROM captures WHERE provider=$p AND conversation_id=$c AND superseded_by IS NULL AND turn_ref IS NOT NULL",
            r => (Ref: r.GetString(0), Index: r.GetInt32(1)), ("$p", p.Provider), ("$c", p.ConversationId)).ToDictionary(x => x.Ref, x => x.Index);
        var pos = order.IndexOf(tref);
        int? target = null;
        for (var j = pos - 1; j >= 0 && target is null; j--)
            if (known.TryGetValue(order[j], out var before)) target = before + 1;
        for (var j = pos + 1; j < order.Count && target is null; j++)
            if (known.TryGetValue(order[j], out var after)) target = after;
        if (target is null)
        {
            if (known.Count > 0) return null;
            var max = Db.Scalar<long?>(c, "SELECT MAX(turn_index) FROM captures WHERE provider=$p AND conversation_id=$c AND superseded_by IS NULL", ("$p", p.Provider), ("$c", p.ConversationId));
            return max is null ? 0 : (int)max.Value + 1;
        }
        var occupied = Db.Scalar<long?>(c, "SELECT id FROM captures WHERE provider=$p AND conversation_id=$c AND superseded_by IS NULL AND turn_index=$i LIMIT 1",
            ("$p", p.Provider), ("$c", p.ConversationId), ("$i", target.Value));
        if (occupied is not null)
            // Every version moves with its turn, so the version history of each turn stays together.
            Db.Exec(c, "UPDATE captures SET turn_index=turn_index+1 WHERE provider=$p AND conversation_id=$c AND turn_index>=$i",
                ("$p", p.Provider), ("$c", p.ConversationId), ("$i", target.Value));
        return target;
    }

    private sealed record CurrentRow(long Id, int Index, string Hash, string Media, string Att, string Text)
    {
        /// <summary>
        /// Same version as this text: the stored hash matches, or the stored text matches once normalized. Rows stored before
        /// a normalization rule existed (Gemini's "You said" label) keep their raw text and hash; the same message captured
        /// again without that interface text is not a new version.
        /// </summary>
        public bool SameAs(string hash) => Hash == hash || Fingerprints.ContentFingerprint(TurnText.Normalize(Text)) == hash;
    }

    private static CurrentRow? Current(SqliteConnection c, CapturePayload p, string where, params (string, object?)[] args) =>
        Db.Query(c, $"SELECT id, turn_index, content_hash, media_json, attachments_json, text FROM captures WHERE provider=$p AND conversation_id=$c AND superseded_by IS NULL AND {where}",
            r => new CurrentRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)),
            [("$p", p.Provider), ("$c", p.ConversationId), .. args]).FirstOrDefault();

    /// <summary>
    /// Same text: not a new version. References that appeared only later (an image that finished loading, or an older
    /// extension that sent none) are added to the existing version.
    /// </summary>
    private static void FillReferences(SqliteConnection c, CurrentRow row, string mediaJson, CapturedTurn t)
    {
        if (row.Media == "[]" && mediaJson != "[]")
            Db.Exec(c, "UPDATE captures SET media_json=$m WHERE id=$id", ("$m", mediaJson), ("$id", row.Id));
        if (row.Att == "[]" && t.Attachments.Count > 0)
            Db.Exec(c, "UPDATE captures SET attachments_json=$a WHERE id=$id", ("$a", JsonSerializer.Serialize(t.Attachments)), ("$id", row.Id));
    }

    private static void Insert(SqliteConnection c, CapturePayload p, CapturedTurn t, int index, string key, string? tref, string text, string hash, string mediaJson, string now, long? supersedes, Counts n)
    {
        var id = Db.Scalar<long>(c, """
            INSERT INTO captures(provider,conversation_id,turn_index,role,turn_key,turn_ref,content_hash,text,url,title,complete,code_blocks_json,tables_json,links_json,attachments_json,media_json,captured_at,received_at)
            VALUES($p,$c,$i,$r,$k,$ref,$h,$t,$u,$ti,1,$code,$tables,$links,$att,$media,$cap,$now) RETURNING id
            """,
            ("$p", p.Provider), ("$c", p.ConversationId), ("$i", index), ("$r", t.Role), ("$k", key), ("$ref", tref), ("$h", hash), ("$t", text), ("$u", p.Url),
            ("$ti", p.Title), ("$code", JsonSerializer.Serialize(t.CodeBlocks)), ("$tables", JsonSerializer.Serialize(t.Tables)),
            ("$links", JsonSerializer.Serialize(t.Links)), ("$att", JsonSerializer.Serialize(t.Attachments)), ("$media", mediaJson), ("$cap", t.CapturedAt ?? now), ("$now", now));
        if (supersedes is not null)
        {
            Db.Exec(c, "UPDATE captures SET superseded_by=$n WHERE id=$o", ("$n", id), ("$o", supersedes.Value));
            n.Revised++;
        }
        n.Stored++;
    }


    public sealed record TurnRow(long Id, int Index, string Role, string Text, string CapturedAt, string Url, string? Title, string CodeJson, string TablesJson, string LinksJson, string AttachmentsJson, int Version, string MediaJson = "[]");

    /// <summary>Current (non-superseded) turns of a conversation in order, with the number of versions per turn.</summary>
    public List<TurnRow> CurrentTurns(string provider, string conversationId)
    {
        using var c = store.Db.Open();
        return Db.Query(c, """
            SELECT id, turn_index, role, text, captured_at, url, title, code_blocks_json, tables_json, links_json, attachments_json, media_json,
                   (SELECT COUNT(DISTINCT x.content_hash) FROM captures x WHERE x.provider=c.provider AND x.conversation_id=c.conversation_id AND x.turn_index=c.turn_index AND x.role=c.role)
            FROM captures c WHERE provider=$p AND conversation_id=$c AND superseded_by IS NULL
            ORDER BY turn_index, CASE role WHEN 'user' THEN 0 ELSE 1 END
            """, r => new TurnRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
            r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetInt32(12), r.GetString(11)), ("$p", provider), ("$c", conversationId));
    }

    public sealed record ConversationInfo(string Provider, string ConversationId, string Url, string? Title, string FirstSeen, string LastActivity, string Status);

    public ConversationInfo? Conversation(string provider, string conversationId)
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT provider, conversation_id, url, title, first_seen_at, last_activity_at, status FROM conversations WHERE provider=$p AND conversation_id=$c",
            r => new ConversationInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)),
            ("$p", provider), ("$c", conversationId)).FirstOrDefault();
    }

    /// <summary>Every captured conversation (provider, id), oldest first.</summary>
    public List<(string Provider, string ConversationId)> Conversations()
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT provider, conversation_id FROM conversations ORDER BY first_seen_at, provider, conversation_id", r => (r.GetString(0), r.GetString(1)));
    }

    public (string LastActivity, string Status)? ConversationState(string provider, string conversationId)
    {
        using var c = store.Db.Open();
        var row = Db.Query(c, "SELECT last_activity_at, status FROM conversations WHERE provider=$p AND conversation_id=$c",
            r => (r.GetString(0), r.GetString(1)), ("$p", provider), ("$c", conversationId)).FirstOrDefault();
        return row == default ? null : row;
    }
}
