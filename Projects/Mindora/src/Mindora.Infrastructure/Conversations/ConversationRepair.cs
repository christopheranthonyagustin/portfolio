using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Infrastructure.Data;

namespace Mindora.Infrastructure.Conversations;

/// <summary>One conversation whose captures belong to several real conversations.</summary>
public sealed record SplitPlan(string Provider, string ConversationId, int Captures, IReadOnlyList<SplitTarget> Targets, IReadOnlyList<long> Unresolved, string? ArtifactNote, int TurnSources);

/// <summary>Where some of its captures go: the real conversation id read from the page address stored with each capture.</summary>
public sealed record SplitTarget(string ConversationId, int Captures, IReadOnlyList<int> TurnIndexes, bool AlreadyExists, string FirstSeen, string LastSeen);

/// <summary>
/// One-off repair for the F3 bug: the extension cut ChatGPT ids at the colon (/c/local-chatgpt:&lt;uuid&gt; became
/// "local-chatgpt"), so separate chats were stored as one conversation whose turns overwrote each other as "revisions".
/// Each capture kept the page address it came from, which holds the full id. <see cref="Plan"/> only reads and reports;
/// <see cref="Apply"/> moves each capture to its real conversation in one transaction, rebuilds the version chains,
/// takes the merged conversation's turns out of search, and marks its old note outdated. Nothing in the vault is deleted
/// or overwritten; the new conversations are published (with transcripts) by the normal settle job.
/// Captures without a usable address are left where they are and listed as unresolved.
/// </summary>
public sealed class ConversationRepair(Store store)
{
    public List<SplitPlan> Plan()
    {
        using var c = store.Db.Open();
        var convs = Db.Query(c, "SELECT provider, conversation_id FROM conversations ORDER BY id", r => (r.GetString(0), r.GetString(1)));
        var plans = new List<SplitPlan>();
        foreach (var (provider, id) in convs)
        {
            var caps = Db.Query(c, "SELECT id, turn_index, url, received_at FROM captures WHERE provider=$p AND conversation_id=$c ORDER BY id",
                r => (Id: r.GetInt64(0), Index: r.GetInt32(1), Url: r.GetString(2), At: r.GetString(3)), ("$p", provider), ("$c", id));
            var derived = caps.Select(x => (Cap: x, Real: ConversationIds.FromUrl(provider, x.Url))).ToList();
            if (!derived.Any(d => d.Real is not null && d.Real != id)) continue;
            var targets = derived.Where(d => d.Real is not null).GroupBy(d => d.Real!).OrderBy(g => g.Min(x => x.Cap.Id))
                .Select(g => new SplitTarget(g.Key, g.Count(), g.Select(x => x.Cap.Index).Distinct().Order().ToList(),
                    g.Key != id && Db.Scalar<long?>(c, "SELECT id FROM conversations WHERE provider=$p AND conversation_id=$c", ("$p", provider), ("$c", g.Key)) is not null,
                    g.Min(x => x.Cap.At)!, g.Max(x => x.Cap.At)!))
                .ToList();
            var note = store.GetArtifactByKey($"conversation:{provider}:{id}")?.NotePath;
            plans.Add(new(provider, id, caps.Count, targets, derived.Where(d => d.Real is null).Select(d => d.Cap.Id).ToList(), note, TurnSources(provider, id).Count));
        }
        return plans;
    }

    /// <summary>Applies the plans. Returns the conversations that now exist (to be published by the settle job).</summary>
    public List<(string Provider, string ConversationId)> Apply(IReadOnlyList<SplitPlan> plans)
    {
        var created = new List<(string, string)>();
        foreach (var plan in plans)
        {
            using var c = store.Db.Open();
            using var tx = c.BeginTransaction(deferred: false);
            var now = Db.Now();
            var caps = Db.Query(c, "SELECT id, turn_index, role, url, title, content_hash, received_at FROM captures WHERE provider=$p AND conversation_id=$c ORDER BY id",
                r => (Id: r.GetInt64(0), Index: r.GetInt32(1), Role: r.GetString(2), Url: r.GetString(3), Title: r.IsDBNull(4) ? null : r.GetString(4), Hash: r.GetString(5), At: r.GetString(6)),
                ("$p", plan.Provider), ("$c", plan.ConversationId));
            var touched = new HashSet<string> { plan.ConversationId };
            foreach (var g in caps.GroupBy(x => ConversationIds.FromUrl(plan.Provider, x.Url)).Where(g => g.Key is not null && g.Key != plan.ConversationId))
            {
                var target = g.Key!;
                var latest = g.Last();
                Db.Exec(c, """
                    INSERT INTO conversations(provider,conversation_id,url,title,first_seen_at,last_activity_at,status)
                    VALUES($p,$c,$u,$t,$f,$l,'open') ON CONFLICT(provider,conversation_id) DO NOTHING
                    """, ("$p", plan.Provider), ("$c", target), ("$u", latest.Url), ("$t", g.Select(x => x.Title).LastOrDefault(t => t is not null)),
                    ("$f", g.Min(x => x.At)), ("$l", g.Max(x => x.At)));
                foreach (var cap in g)
                {
                    var key = $"{plan.Provider}|{target}|{cap.Index}|{cap.Role}";
                    if (Db.Scalar<long?>(c, "SELECT id FROM captures WHERE turn_key=$k", ("$k", key)) is not null) key += "|" + cap.Hash[..16];
                    if (Db.Scalar<long?>(c, "SELECT id FROM captures WHERE turn_key=$k", ("$k", key)) is not null) key += "|r" + cap.Id;
                    Db.Exec(c, "UPDATE captures SET conversation_id=$c, turn_key=$k WHERE id=$id", ("$c", target), ("$k", key), ("$id", cap.Id));
                }
                touched.Add(target);
                created.Add((plan.Provider, target));
            }
            // Version chains: within each real conversation, every capture of a turn is superseded by the next one of that turn.
            foreach (var conv in touched)
            {
                var all = Db.Query(c, "SELECT id, turn_index, role FROM captures WHERE provider=$p AND conversation_id=$c ORDER BY id",
                    r => (Id: r.GetInt64(0), Index: r.GetInt32(1), Role: r.GetString(2)), ("$p", plan.Provider), ("$c", conv));
                foreach (var turn in all.GroupBy(x => (x.Index, x.Role)))
                {
                    var ids = turn.Select(x => x.Id).ToList();
                    for (var i = 0; i < ids.Count; i++)
                        Db.Exec(c, "UPDATE captures SET superseded_by=$n WHERE id=$id", ("$n", i + 1 < ids.Count ? ids[i + 1] : null), ("$id", ids[i]));
                }
            }
            var remaining = Db.Scalar<long>(c, "SELECT COUNT(*) FROM captures WHERE provider=$p AND conversation_id=$c", ("$p", plan.Provider), ("$c", plan.ConversationId));
            Db.Exec(c, "UPDATE conversations SET status=$s WHERE provider=$p AND conversation_id=$c",
                ("$s", remaining == 0 ? "split" : "open"), ("$p", plan.Provider), ("$c", plan.ConversationId));
            Store.Audit(c, "conversation.split", $"{plan.Provider}:{plan.ConversationId}",
                new { into = plan.Targets.Select(t => t.ConversationId), unresolved = plan.Unresolved.Count, remaining }, tx);
            tx.Commit();

            // The merged conversation's indexed turns mixed several chats: they leave search (versions and raw text are kept).
            foreach (var s in TurnSources(plan.Provider, plan.ConversationId))
            {
                store.DeleteChunks(s.Id);
                store.SetSourceStatus(s.Id, SourceStatus.Missing, "Conversation was split into the real conversations it mixed (repair-conversations).");
            }
            if (store.GetArtifactByKey($"conversation:{plan.Provider}:{plan.ConversationId}") is { } art)
            {
                store.SetArtifactStatus(art.Id, "outdated", "Its conversation mixed several chats and was split; see the new transcripts. The note was left as it is.");
                store.Flag($"conversation:{plan.Provider}:{plan.ConversationId}", "outdated",
                    $"Note '{art.NotePath}' was built from several chats merged by an extension bug. The chats were split; delete this note when you no longer need it.");
            }
            foreach (var t in plan.Targets.Where(t => t.ConversationId != plan.ConversationId))
                store.Enqueue("conversation.settle", $"conv:{plan.Provider}:{t.ConversationId}:repair", new { provider = plan.Provider, conversationId = t.ConversationId });
        }
        return created;
    }

    /// <summary>Indexed turns of exactly this conversation ("conv:chatgpt:local-chatgpt:3:user", not "conv:chatgpt:local-chatgpt:&lt;uuid&gt;:3:user").</summary>
    private List<SourceRow> TurnSources(string provider, string id)
    {
        var prefix = $"conv:{provider}:{id}:".ToLowerInvariant();
        return store.ListSources(identityPrefix: prefix)
            .Where(s => System.Text.RegularExpressions.Regex.IsMatch(s.Identity[prefix.Length..], @"^\d+:(user|assistant)$")).ToList();
    }
}
