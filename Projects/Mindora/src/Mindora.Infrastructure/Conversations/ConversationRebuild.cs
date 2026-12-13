using System.Text.Json;
using Mindora.Core.Conversations;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Conversations;

/// <summary>One message of a rebuilt conversation, in reconstructed order.</summary>
public sealed record RebuiltTurn(int Position, string Role, string Identity, long LatestCaptureId, int Captures, IReadOnlyList<int> IndexesSeen, string FirstSeen, string Preview);

/// <summary>What the rebuild would do to one conversation.</summary>
/// <param name="Verdict">rebuild | needs-review | unchanged</param>
public sealed record RebuildPlan(
    string Provider, string ConversationId, string? Title, int Captures, int CurrentTurns, int DistinctMessages,
    string Verdict, IReadOnlyList<string> Reasons, int Segments, int OrderConflicts, IReadOnlyList<string> RepeatedMessages,
    IReadOnlyList<int> SameRoleNeighbours, IReadOnlyList<RebuiltTurn> Turns, string? TranscriptPath, string TranscriptAction);

/// <summary>
/// One-off rebuild for conversations captured by the older extension from the signed-in ChatGPT page, which numbered
/// messages by their position on a virtualized page. As the page scrolled, a different message got the same number and
/// was stored as a new "version" of the turn at that number, so the stored turns are a mix of real messages, some lost
/// behind others as superseded versions.
///
/// Nothing was deleted: every message the page showed is still in the capture history. Each payload was stored in one
/// transaction (same received_at), with the page's own order in its turn numbers, so each payload is a correct partial
/// order of the messages it contained. <see cref="Plan"/> merges those partial orders (a topological sort, ties broken by
/// first capture) into one order of distinct messages (role + normalized text). It only reads.
///
/// A conversation is rebuilt only when its history shows the same message under more than one turn number (the sign of
/// page-order numbering). It is left for review, not rebuilt, when the order cannot be read with confidence: the history
/// falls into separate segments with no message in common, partial orders contradict each other, or the same text was
/// sent twice in one payload (a genuine repeat that merging by text would collapse).
///
/// <see cref="Apply"/> changes only turn numbers and version links of captures (text, hashes and history are kept),
/// writing the previous values to a manifest first, and schedules the normal settle job, which republishes the
/// transcript: in place when the file is as Mindora wrote it, as a proposal when the user edited it.
/// </summary>
public sealed class ConversationRebuild(Store store, GeneratedNotes notes, VaultPaths vault)
{
    private sealed record Cap(long Id, int Index, string Role, string Text, string At, long? SupersededBy, string? Ref);

    public List<RebuildPlan> Plan(string? provider = null)
    {
        using var c = store.Db.Open();
        var convs = Db.Query(c, "SELECT provider, conversation_id, title FROM conversations WHERE ($p IS NULL OR provider=$p) ORDER BY id",
            r => (P: r.GetString(0), C: r.GetString(1), T: r.IsDBNull(2) ? null : r.GetString(2)), ("$p", provider));
        var plans = new List<RebuildPlan>();
        foreach (var (p, id, title) in convs)
        {
            var caps = Db.Query(c, "SELECT id, turn_index, role, text, received_at, superseded_by, turn_ref FROM captures WHERE provider=$p AND conversation_id=$c ORDER BY id",
                r => new Cap(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : r.GetString(6)),
                ("$p", p), ("$c", id));
            if (caps.Count == 0) continue;
            plans.Add(PlanOne(p, id, title, caps));
        }
        return plans;
    }

    private static string Identity(Cap x) => x.Role + "|" + Fingerprints.ContentFingerprint(TurnText.Normalize(x.Text));

    private RebuildPlan PlanOne(string provider, string id, string? title, List<Cap> caps)
    {
        var current = caps.Count(x => x.SupersededBy is null);
        var byIdentity = caps.GroupBy(Identity).ToDictionary(g => g.Key, g => g.ToList());
        var firstSeen = byIdentity.ToDictionary(kv => kv.Key, kv => kv.Value.Min(x => x.Id));
        var reasons = new List<string>();

        // Payloads: captures stored together, in the page's order.
        var payloads = caps.GroupBy(x => x.At).Select(g => g.OrderBy(x => x.Index).ThenBy(x => x.Role == "user" ? 0 : 1).ToList()).ToList();
        var repeats = payloads.SelectMany(g => g.GroupBy(Identity).Where(x => x.Count() > 1).Select(x => x.Key)).Distinct().ToList();

        var edges = new Dictionary<string, HashSet<string>>();
        foreach (var k in byIdentity.Keys) edges[k] = [];
        foreach (var g in payloads)
            for (var i = 1; i < g.Count; i++)
            {
                var (a, b) = (Identity(g[i - 1]), Identity(g[i]));
                if (a != b) edges[a].Add(b);
            }
        var (order, conflicts) = TopoSort(edges, firstSeen);
        var segments = Segments(edges);

        var moved = byIdentity.Values.Count(v => v.Select(x => x.Index).Distinct().Count() > 1);
        var keyed = caps.Any(x => x.Ref is not null);
        string verdict;
        if (keyed) { verdict = "unchanged"; reasons.Add("already captured with message keys (new extension); positions come from the keys"); }
        else if (moved == 0) { verdict = "unchanged"; reasons.Add("every message was always captured under the same turn number; stored order is reliable"); }
        else
        {
            reasons.Add($"{moved} message(s) were captured under more than one turn number (page-order numbering)");
            verdict = "rebuild";
            if (segments > 1) { verdict = "needs-review"; reasons.Add($"the history falls into {segments} segments with no message in common; their relative order is unknown"); }
            if (conflicts > 0) { verdict = "needs-review"; reasons.Add($"{conflicts} contradicting order(s) between payloads"); }
            if (repeats.Count > 0) { verdict = "needs-review"; reasons.Add($"{repeats.Count} text(s) sent twice in one payload (genuine repeats would be merged)"); }
        }

        var turns = order.Select((k, i) =>
        {
            var v = byIdentity[k];
            var latest = v.MaxBy(x => x.Id)!;
            var text = TurnText.Normalize(latest.Text).ReplaceLineEndings(" ");
            return new RebuiltTurn(i, latest.Role, k, latest.Id, v.Count, v.Select(x => x.Index).Distinct().Order().ToList(), v.MinBy(x => x.Id)!.At,
                text.Length > 70 ? text[..70] + "…" : text);
        }).ToList();
        var sameRole = turns.Skip(1).Where(t => t.Role == turns[t.Position - 1].Role).Select(t => t.Position).ToList();
        if (verdict == "rebuild" && sameRole.Count > 0)
            reasons.Add($"{sameRole.Count} place(s) where two messages of the same role follow each other (an earlier answer, a regeneration or a message the page never showed)");

        var (path, action) = TranscriptAction(provider, id, verdict);
        return new(provider, id, title, caps.Count, current, byIdentity.Count, verdict, reasons, segments, conflicts, repeats, sameRole, turns, path, action);
    }

    /// <summary>Kahn's algorithm; among messages that may come next, the one captured first. A cycle is broken the same way.</summary>
    private static (List<string> Order, int Conflicts) TopoSort(Dictionary<string, HashSet<string>> edges, Dictionary<string, long> firstSeen)
    {
        var indeg = edges.Keys.ToDictionary(k => k, _ => 0);
        foreach (var e in edges.Values) foreach (var b in e) indeg[b]++;
        var done = new HashSet<string>();
        var order = new List<string>();
        var conflicts = 0;
        while (order.Count < edges.Count)
        {
            var ready = indeg.Where(kv => kv.Value == 0 && !done.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            string next;
            if (ready.Count > 0) next = ready.MinBy(k => firstSeen[k])!;
            else { next = indeg.Keys.Where(k => !done.Contains(k)).MinBy(k => firstSeen[k])!; conflicts++; }
            done.Add(next);
            order.Add(next);
            indeg[next] = -1;
            foreach (var b in edges[next]) if (!done.Contains(b)) indeg[b]--;
        }
        return (order, conflicts);
    }

    private static int Segments(Dictionary<string, HashSet<string>> edges)
    {
        var parent = edges.Keys.ToDictionary(k => k, k => k);
        string Find(string x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        foreach (var (a, bs) in edges) foreach (var b in bs) parent[Find(a)] = Find(b);
        return edges.Keys.Select(Find).Distinct().Count();
    }

    private (string? Path, string Action) TranscriptAction(string provider, string id, string verdict)
    {
        var art = store.GetArtifactByKey($"conversation:transcript:{provider}:{id}");
        var live = notes.LivePath(art);
        if (verdict != "rebuild") return (live, "not changed");
        if (art is null || live is null) return (null, "created by the settle job (no transcript yet)");
        var file = File.ReadAllText(vault.Resolve(live));
        return Fingerprints.Sha256(file) == art.ContentHash
            ? (live, "updated in place (the file is as Mindora wrote it; the previous text is kept as a revision)")
            : (live, "proposal for your approval (you edited the file; it is not overwritten)");
    }

    /// <summary>
    /// Applies the plans whose verdict is "rebuild". Before changing anything, writes every affected capture's previous turn
    /// number and version link to <paramref name="manifestPath"/> (JSON), so the change can be reversed. Returns the
    /// conversations changed (published again by the settle job).
    /// </summary>
    public List<(string Provider, string ConversationId)> Apply(IReadOnlyList<RebuildPlan> plans, string manifestPath)
    {
        var todo = plans.Where(p => p.Verdict == "rebuild").ToList();
        using var c = store.Db.Open();
        var manifest = todo.Select(p => new
        {
            p.Provider, p.ConversationId,
            captures = Db.Query(c, "SELECT id, turn_index, superseded_by FROM captures WHERE provider=$p AND conversation_id=$c ORDER BY id",
                r => new { id = r.GetInt64(0), turn_index = r.GetInt32(1), superseded_by = r.IsDBNull(2) ? (long?)null : r.GetInt64(2) }, ("$p", p.Provider), ("$c", p.ConversationId))
        }).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(manifestPath))!);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new { written = Db.Now(), conversations = manifest }, new JsonSerializerOptions { WriteIndented = true }));

        var changed = new List<(string, string)>();
        foreach (var p in todo)
        {
            using var tx = c.BeginTransaction(deferred: false);
            var caps = Db.Query(c, "SELECT id, turn_index, role, text, received_at, superseded_by, turn_ref FROM captures WHERE provider=$p AND conversation_id=$c",
                r => new Cap(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : r.GetString(6)),
                ("$p", p.Provider), ("$c", p.ConversationId));
            var pos = p.Turns.ToDictionary(t => t.Identity);
            // Every capture of a message moves to the message's position; the latest capture is its current version.
            foreach (var x in caps)
            {
                if (!pos.TryGetValue(Identity(x), out var t)) continue;
                Db.Exec(c, "UPDATE captures SET turn_index=$i, superseded_by=$s WHERE id=$id",
                    ("$i", t.Position), ("$s", x.Id == t.LatestCaptureId ? null : t.LatestCaptureId), ("$id", x.Id));
            }
            Store.Audit(c, "conversation.rebuilt", $"{p.Provider}:{p.ConversationId}", new { before = p.CurrentTurns, after = p.Turns.Count, manifest = manifestPath });
            tx.Commit();
            store.Enqueue("conversation.settle", $"conv:{p.Provider}:{p.ConversationId}:rebuild", new { provider = p.Provider, conversationId = p.ConversationId });
            changed.Add((p.Provider, p.ConversationId));
        }
        return changed;
    }
}
