using System.Text.Json;
using Mindora.Core.Knowledge;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Knowledge;

public sealed record RenderResult(int Created, int Updated, int Unchanged, int Proposed, int Skipped, List<string> Paths)
{
    public override string ToString() => $"created {Created}, updated {Updated}, unchanged {Unchanged}, proposed {Proposed}, skipped {Skipped}";
}

/// <summary>
/// Phase 3: renders knowledge records into Obsidian.
/// <list type="bullet">
/// <item><c>Records/&lt;Type&gt;/&lt;name&gt;.md</c>: one note per record with its current state, every piece of evidence
/// (the quote, who said it, a link to the transcript turn), a dated history and links to related records.</item>
/// <item><c>Home.md</c> and <c>Dashboards/</c> (Skills by stage, Timeline, Projects, Review queue): plain Markdown, no plugin.</item>
/// </list>
/// Each record note ends with a <c>## My notes</c> section that Mindora never rewrites: it is carried over as it is on every
/// render. If you edit the generated part of a note, Mindora sees that its hash no longer matches what it wrote and
/// proposes the update instead of overwriting it. A note you deleted is not recreated; a note you moved is followed.
/// </summary>
public sealed class RecordRenderer(MindoraOptions options, Store store, VaultPaths vault, VaultWriter writer, GeneratedNotes notes)
{
    public const string RecordKind = "KnowledgeRecord", DashboardKind = "Dashboard", ReconciliationKind = "ReconciliationNote";
    public static string ReconciliationKey(long entryId) => $"reconciliation:{entryId}";
    public const string MyNotesHeading = "## My notes";
    private const string MyNotesPlaceholder = "*(Your own notes. Mindora never changes this section.)*";

    private string Knowledge => options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/');

    public static string KeyFor(long recordId) => $"record:{recordId}";

    public static string Folder(string type) => type switch
    {
        RecordTypes.Profile => "Profile", RecordTypes.Employment => "Employment", RecordTypes.Skill => "Skills", RecordTypes.Learning => "Learning",
        RecordTypes.Certification => "Certifications", RecordTypes.Project => "Projects", RecordTypes.Activity => "Activities",
        RecordTypes.Achievement => "Achievements", RecordTypes.Topic => "Topics", RecordTypes.Artifact => "Artifacts",
        RecordTypes.Organization => "Organizations", RecordTypes.Person => "People", RecordTypes.Opportunity => "Opportunities",
        RecordTypes.Decision => "Decisions", RecordTypes.Research => "Research", RecordTypes.Task => "Tasks", RecordTypes.Document => "Documents",
        RecordTypes.Conversation => "Conversations", _ => "Other"
    };

    private static string TypeLabel(string type) => type switch
    {
        RecordTypes.Learning => "Learning event", RecordTypes.Topic => "Technical topic", _ => char.ToUpperInvariant(type[0]) + type[1..]
    };

    // ---------------------------------------------------------------- data

    private sealed record Rec(long Id, string Type, string Name, List<string> Aliases, Dictionary<string, string> State, string? Stage,
        string FirstSeen, string LastSeen, string Status, long? MergedInto);
    private sealed record Ev(long Id, long RecordId, string SourceRef, string SourceKind, string? Provider, string? ConversationId, int? TurnIndex,
        string Quote, string Claim, string Speaker, string Signal, string? Project, string ObservedAt);
    private sealed record Event(long RecordId, string At, string Kind, string Detail);
    private sealed record LinkRow(long From, long To, string Kind);

    private sealed class Data
    {
        public required List<Rec> Records { get; init; }
        public required ILookup<long, Ev> Evidence { get; init; }
        public required ILookup<long, Event> Events { get; init; }
        public required List<LinkRow> Links { get; init; }
        public required List<KnowledgeFlag> Flags { get; init; }
        public required Dictionary<long, string> Paths { get; init; }
        public required ILookup<long, KnowledgeReconciler.EntryRow> Entries { get; init; }
        public Rec? Get(long id) => Records.FirstOrDefault(r => r.Id == id);
    }

    private Data Load()
    {
        using var c = store.Db.Open();
        var records = Db.Query(c, "SELECT id,type,canonical_name,aliases_json,state_json,stage,first_seen,last_seen,status,merged_into FROM knowledge_records ORDER BY type, canonical_name COLLATE NOCASE",
            r => new Rec(r.GetInt64(0), r.GetString(1), r.GetString(2), JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [],
                JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(4)) ?? [], r.IsDBNull(5) ? null : r.GetString(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetInt64(9)));
        var evidence = Db.Query(c, "SELECT id,record_id,source_ref,source_kind,provider,conversation_id,turn_index,quote,claim,speaker,signal,project,observed_at FROM record_evidence ORDER BY observed_at, id",
            r => new Ev(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetInt32(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), r.GetString(12)));
        var events = Db.Query(c, "SELECT record_id,at,kind,detail_json FROM record_events ORDER BY at, id", r => new Event(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        var links = Db.Query(c, "SELECT from_id,to_id,kind FROM record_links ORDER BY id", r => new LinkRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2)));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<long, string>();
        foreach (var r in records)
        {
            // A record keeps the path its note already has (renamed or moved by you); new ones get a unique name.
            if (store.GetArtifactByKey(KeyFor(r.Id)) is { } art && notes.LivePath(art) is { } live) { paths[r.Id] = live; used.Add(live); continue; }
            var baseName = NoteBuilder.SafeFileName(r.Name, 80);
            var rel = $"{Knowledge}/Records/{Folder(r.Type)}/{baseName}.md";
            if (used.Contains(rel) || OccupiedByOther(rel, KeyFor(r.Id))) rel = $"{Knowledge}/Records/{Folder(r.Type)}/{baseName} ({r.Id}).md";
            used.Add(rel);
            paths[r.Id] = rel;
        }
        return new Data
        {
            Records = records, Evidence = evidence.ToLookup(e => e.RecordId), Events = events.ToLookup(e => e.RecordId), Links = links,
            Flags = store.OpenFlags().Where(f => f.Subject.StartsWith("record:", StringComparison.Ordinal)).ToList(), Paths = paths,
            Entries = KnowledgeReconciler.Entries(store).ToLookup(e => e.RecordId)
        };
    }

    private bool OccupiedByOther(string rel, string key)
    {
        var full = vault.Resolve(rel);
        return File.Exists(full) && ObsidianParser.Parse(File.ReadAllText(full)).MindoraId != key;
    }

    private string Link(Data d, long id, string? label = null)
    {
        var r = d.Get(id);
        var path = d.Paths.GetValueOrDefault(id);
        if (r is null || path is null) return label ?? $"record {id}";
        return $"[[{path[..^3]}|{(label ?? r.Name).Replace("|", "/").Replace("]", ")")}]]";
    }

    private string TurnLink(Ev e)
    {
        if (e.Provider is null || e.ConversationId is null) return e.SourceRef;
        var art = store.GetArtifactByKey(TranscriptPublisher.KeyFor(e.Provider, e.ConversationId));
        var label = $"{TranscriptPublisher.ProviderName(e.Provider)}: {art?.Title ?? e.ConversationId}, turn {e.TurnIndex}";
        return art is null ? label : $"[[{art.NotePath[..^3]}|{label.Replace("|", "/").Replace("]", ")")}]]";
    }

    private static string Who(string speaker) => speaker switch { Speakers.User => "you", Speakers.Assistant => "the assistant", _ => "a document" };
    private static string Day(string iso) => iso.Length >= 10 ? iso[..10] : iso;
    private static string Quote(string q) => q.Replace("\r", "").Replace("\n", " ").Trim();

    // ---------------------------------------------------------------- notes

    /// <summary>The generated part of a record note (everything above "## My notes").</summary>
    private string RecordNote(Data d, Rec r)
    {
        var ev = d.Evidence[r.Id].ToList();
        var related = d.Links.Where(l => l.From == r.Id || l.To == r.Id).ToList();
        var sources = ev.Select(e => e.Provider is null ? e.SourceRef : $"{e.Provider}:{e.ConversationId}").Distinct().ToList();
        var nb = new NoteBuilder()
            .Front("type", r.Type)
            .Front("mindora_id", KeyFor(r.Id))
            .Front("mindora_kind", "knowledge-record")
            .Front(r.Type == RecordTypes.Skill ? "stage" : "status", r.Type == RecordTypes.Skill ? r.Stage ?? "None" : r.Status)
            .Front("first_seen", Day(r.FirstSeen))
            .Front("last_seen", Day(r.LastSeen))
            .Front("sources", sources)
            .Front("related", related.Select(l => d.Get(l.From == r.Id ? l.To : l.From)?.Name).OfType<string>().Distinct().ToList())
            .Front("aliases", r.Aliases)
            .Front("tags", new[] { "mindora/record", "mindora/record/" + r.Type })
            .H1(r.Name);

        if (r.Status == "merged" && r.MergedInto is { } into)
        {
            nb.Callout("note", "Merged", $"This record was merged into {Link(d, into)}. Its evidence and history continue there.");
            return nb.Build();
        }

        var you = ev.Count(e => e.Speaker == Speakers.User);
        var summary = $"{TypeLabel(r.Type)}" + (r.Type == RecordTypes.Skill ? $" · stage **{r.Stage ?? "None"}**" : "") +
                      $" · {ev.Count} piece(s) of evidence ({you} in your own words) · first seen {Day(r.FirstSeen)}, last seen {Day(r.LastSeen)}.";
        nb.Callout("abstract", "Summary", summary + "\nBuilt only from quoted evidence below; the assistant's words never count as evidence about you.");

        nb.H2("Current state");
        var state = r.State.OrderBy(kv => kv.Key).Select(kv => $"**{kv.Key}**: {kv.Value}").ToList();
        if (r.Type == RecordTypes.Skill) state.Insert(0, $"**stage**: {r.Stage ?? "None"}");
        if (r.Aliases.Count > 0) state.Add("**also called**: " + string.Join(", ", r.Aliases));
        if (state.Count == 0) nb.Para("*(no attributes yet)*"); else nb.Bullets(state);

        var conflicts = d.Flags.Where(f => f.Subject == KeyFor(r.Id)).ToList();
        if (conflicts.Count > 0)
            nb.Callout("warning", "Waiting for your decision", string.Join("\n", conflicts.Select(f => "- " + f.Detail)));

        nb.H2("Evidence");
        if (ev.Count == 0) nb.Para("*(none)*");
        foreach (var e in ev)
        {
            var meta = $"{Day(e.ObservedAt)} · {TurnLink(e)} · said by {Who(e.Speaker)}" + (e.Signal != Signals.Mention ? $" · {e.Signal}" : "") + (e.Project is null ? "" : $" · project {e.Project}");
            nb.Raw($"> {Quote(e.Quote)}\n\n{meta}" + (string.IsNullOrWhiteSpace(e.Claim) ? "" : $"  \nClaim: {e.Claim.Trim()}"));
        }

        var recon = d.Entries[r.Id].Where(e => e.Kind != ReconciliationKinds.New).ToList();
        if (recon.Count > 0)
        {
            nb.H2("Reconciliation");
            nb.Bullets(recon.Select(e => $"{Day(e.CreatedAt)} · " + (e.NotePath is { } np ? $"[[{np[..^3]}|{ReconciliationKinds.Label(e.Kind)}]]" : ReconciliationKinds.Label(e.Kind)) +
                (e.Attribute is null ? "" : $" of {e.Attribute}") + $" · {e.Verification}"));
        }

        if (related.Count > 0)
        {
            nb.H2("Links");
            nb.Bullets(related.Select(l => l.From == r.Id ? $"{l.Kind} {Link(d, l.To)}" : $"{Link(d, l.From)} {l.Kind} this"));
        }

        nb.H2("History");
        nb.Bullets(d.Events[r.Id].Where(e => e.Kind != "evidence-added").Select(e => $"{Day(e.At)} · {EventText(d, e)}")
            .Concat(ev.GroupBy(e => Day(e.ObservedAt)).Select(g => $"{g.Key} · evidence added ({g.Count()})")).OrderBy(s => s, StringComparer.Ordinal));
        return nb.Build();
    }

    private string EventText(Data d, Event e)
    {
        JsonElement x;
        try { x = JsonDocument.Parse(e.Detail).RootElement; } catch (JsonException) { return e.Kind; }
        string S(string k) => x.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
        return e.Kind switch
        {
            "created" => "created",
            "stage-set" => $"stage set to {S("to")}",
            "stage-changed" => $"stage {S("from")} → {S("to")}",
            "updated" => $"{S("attribute")} set to {S("value")}",
            "contradiction-flagged" => $"contradiction on {S("attribute")}: kept {S("kept")}, other value {S("other")} (review queue)",
            "alias-added" => $"also called {S("alias")}",
            "matched-by-similarity" => $"matched '{S("name")}' by similarity {S("score")}",
            "uncertain-merge" => $"may be the same as {S("other_name")} (review queue)",
            "merged" => $"merged with {S("name")}",
            "merged-into" => "merged into another record",
            "linked" => long.TryParse(S("to"), out var to) ? $"linked: {S("kind")} {Link(d, to)}" : "linked",
            "reconciliation" => $"reconciliation: {ReconciliationKinds.Label(S("kind")).ToLowerInvariant()}" + (S("attribute") is { Length: > 0 } a ? $" of {a}" : ""),
            _ => e.Kind
        };
    }

    // ---------------------------------------------------------------- dashboards

    private string Dashboard(string key, string title, Action<NoteBuilder> body)
    {
        var nb = new NoteBuilder().Front("type", "dashboard").Front("mindora_id", key).Front("mindora_kind", "dashboard")
            .Front("updated", DateTime.UtcNow.ToString("yyyy-MM-dd")).Front("tags", new[] { "mindora/dashboard" }).H1(title);
        body(nb);
        return nb.Build();
    }

    private string Home(Data d)
    {
        var active = d.Records.Where(r => r.Status == "active").ToList();
        return Dashboard("dashboard:home", "Home", nb =>
        {
            nb.Para("Your knowledge as Mindora has recorded it, built only from quoted evidence. Conversations are kept unchanged in [[" + Knowledge + "/Evidence/Conversations|Evidence]].");
            var profile = active.FirstOrDefault(r => r.Type == RecordTypes.Profile);
            nb.H2("Profile");
            nb.Bullets(active.Where(r => r.Type == RecordTypes.Profile).Select(r => Link(d, r.Id) + (r.State.TryGetValue("value", out var v) ? $": {v}" : "")).DefaultIfEmpty("*(no profile facts yet)*"));
            nb.H2("Dashboards");
            nb.Bullets([$"[[{Knowledge}/Dashboards/Skills by stage|Skills by stage]]", $"[[{Knowledge}/Dashboards/Projects|Projects]]",
                $"[[{Knowledge}/Dashboards/Timeline|Timeline]]", $"[[{Knowledge}/Dashboards/Review queue|Review queue]] ({d.Flags.Count} open)"]);
            nb.H2("Active projects");
            nb.Bullets(active.Where(r => r.Type == RecordTypes.Project).OrderByDescending(r => r.LastSeen).Take(10).Select(r => $"{Link(d, r.Id)} · last seen {Day(r.LastSeen)}").DefaultIfEmpty("*(none yet)*"));
            nb.H2("Recently raised skills");
            var raised = d.Records.Where(r => r.Type == RecordTypes.Skill && r.Status == "active")
                .Select(r => (r, e: d.Events[r.Id].LastOrDefault(e => e.Kind is "stage-set" or "stage-changed"))).Where(x => x.e is not null)
                .OrderByDescending(x => x.e!.At).Take(10).Select(x => $"{Link(d, x.r.Id)} · {x.r.Stage} · {Day(x.e!.At)}");
            nb.Bullets(raised.DefaultIfEmpty("*(none yet)*"));
            nb.H2("Records");
            nb.Bullets(RecordTypes.All.Select(t => (t, n: active.Count(r => r.Type == t))).Where(x => x.n > 0).Select(x => $"{TypeLabel(x.t)}: {x.n}").DefaultIfEmpty("*(no records yet: extraction is off or has not run)*"));
        });
    }

    private string SkillsByStage(Data d) => Dashboard("dashboard:skills", "Skills by stage", nb =>
    {
        nb.Para("A stage rises only when new evidence meets its rule. Implemented, Demonstrated and Achievement verified need a document; a chat alone never reaches them.");
        var skills = d.Records.Where(r => r.Type == RecordTypes.Skill && r.Status == "active").ToList();
        foreach (var stage in Enum.GetValues<SkillStage>().Reverse())
        {
            var label = StageRules.Label(stage);
            var list = skills.Where(r => (r.Stage ?? "None") == label).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) continue;
            nb.H2($"{label} ({list.Count})");
            nb.Bullets(list.Select(r => $"{Link(d, r.Id)} · {d.Evidence[r.Id].Count()} evidence · last seen {Day(r.LastSeen)}"));
        }
        if (skills.Count == 0) nb.Para("*(no skills recorded yet)*");
    });

    private string Projects(Data d) => Dashboard("dashboard:projects", "Projects", nb =>
    {
        var projects = d.Records.Where(r => r.Type == RecordTypes.Project && r.Status == "active").OrderByDescending(r => r.LastSeen).ToList();
        if (projects.Count == 0) { nb.Para("*(no projects recorded yet)*"); return; }
        nb.Raw("| Project | Skills used | Evidence | First seen | Last seen |\n|---|---|---:|---|---|\n" + string.Join("\n", projects.Select(p =>
        {
            var skills = d.Links.Where(l => l.To == p.Id && l.Kind == "used-in").Select(l => Link(d, l.From)).ToList();
            return $"| {Link(d, p.Id)} | {(skills.Count == 0 ? "" : string.Join(", ", skills))} | {d.Evidence[p.Id].Count()} | {Day(p.FirstSeen)} | {Day(p.LastSeen)} |";
        })));
    });

    private string Timeline(Data d) => Dashboard("dashboard:timeline", "Timeline", nb =>
    {
        nb.Para("What changed, newest first: new records, raised stages, contradictions and merges.");
        var items = d.Records.SelectMany(r => d.Events[r.Id].Where(e => e.Kind is not ("evidence-added" or "linked" or "merged-into" or "reconciliation")).Select(e => (e.At, Text: $"{Link(d, r.Id)} ({TypeLabel(r.Type).ToLowerInvariant()}): {EventText(d, e)}")))
            .OrderByDescending(x => x.At).Take(300).ToList();
        if (items.Count == 0) { nb.Para("*(nothing yet)*"); return; }
        foreach (var day in items.GroupBy(x => Day(x.At)))
        {
            nb.H2(day.Key);
            nb.Bullets(day.Select(x => x.Text));
        }
    });

    private string ReviewQueue(Data d) => Dashboard("dashboard:review", "Review queue", nb =>
    {
        nb.Para("Contradictions and possible duplicates. Mindora never overwrites a value or merges records it is unsure about; they wait here for you.");
        var waiting = d.Records.SelectMany(r => d.Entries[r.Id]).Where(e => e.Verification == "needs-review").OrderByDescending(e => e.Id).ToList();
        if (waiting.Count > 0)
        {
            nb.H2($"Reconciliation to review ({waiting.Count})");
            nb.Bullets(waiting.Take(300).Select(e => $"{Link(d, e.RecordId)}: " + (e.NotePath is { } np ? $"[[{np[..^3]}|{ReconciliationKinds.Label(e.Kind)}]]" : ReconciliationKinds.Label(e.Kind)) +
                (e.Attribute is null ? "" : $" of {e.Attribute}") + $" · {Day(e.CreatedAt)}"));
        }
        if (d.Flags.Count == 0) { if (waiting.Count == 0) nb.Para("*(nothing waiting)*"); return; }
        foreach (var g in d.Flags.GroupBy(f => f.Kind.Split(':')[0]))
        {
            nb.H2(g.Key switch { "contradiction" => "Contradictions", "uncertain-merge" => "Possibly the same", "merge-blocked" => "Not merged (values differ)", _ => g.Key });
            nb.Bullets(g.Select(f => long.TryParse(f.Subject.AsSpan(7), out var id) ? $"{Link(d, id)}: {f.Detail} · {Day(f.CreatedAt)}" : f.Detail));
        }
    });

    // ---------------------------------------------------------------- publishing

    /// <summary>Renders every record, Home and the dashboards. Unchanged notes are left as they are.</summary>
    public RenderResult RenderAll()
    {
        var d = Load();
        int created = 0, updated = 0, unchanged = 0, proposed = 0, skipped = 0;
        var paths = new List<string>();
        void Count(WriteResult w, string path)
        {
            switch (w.Outcome) { case "created": created++; break; case "updated": updated++; break; case "unchanged": unchanged++; break; case "proposed": proposed++; break; default: skipped++; break; }
            paths.Add(path);
        }
        // Reconciliation notes first, so the record notes and the review queue can link to them.
        foreach (var (w, path) in RenderReconciliation(d)) Count(w, path);
        if (paths.Count > 0) d = Load();
        foreach (var r in d.Records.Where(r => r.Status == "active" || store.GetArtifactByKey(KeyFor(r.Id)) is not null))
        {
            var (w, path) = PublishRecord(KeyFor(r.Id), r.Name, d.Paths[r.Id], RecordNote(d, r));
            Count(w, path);
        }
        foreach (var (key, rel, body) in new[]
        {
            ("dashboard:home", $"{Knowledge}/Home.md", Home(d)),
            ("dashboard:skills", $"{Knowledge}/Dashboards/Skills by stage.md", SkillsByStage(d)),
            ("dashboard:timeline", $"{Knowledge}/Dashboards/Timeline.md", Timeline(d)),
            ("dashboard:projects", $"{Knowledge}/Dashboards/Projects.md", Projects(d)),
            ("dashboard:review", $"{Knowledge}/Dashboards/Review queue.md", ReviewQueue(d)),
        })
        {
            // The "updated" date alone is not a change: compare without it.
            var fp = Fingerprints.ContentFingerprint(System.Text.RegularExpressions.Regex.Replace(body, "^updated: .*$", "", System.Text.RegularExpressions.RegexOptions.Multiline));
            if (notes.IsUpToDate(key, fp)) { unchanged++; paths.Add(rel); continue; }
            var (w, path) = notes.Publish(key, DashboardKind, Path.GetFileNameWithoutExtension(rel), rel, body, fp, "knowledge dashboard", []);
            Count(w, path);
        }
        var result = new RenderResult(created, updated, unchanged, proposed, skipped, paths);
        store.Audit("knowledge.rendered", Knowledge, new { created, updated, unchanged, proposed, skipped });
        return result;
    }

    /// <summary>
    /// One note per reconciliation entry, under <c>Reconciliation/</c>. Write-once: a note that exists is never rewritten,
    /// and a note you deleted is not recreated. The note links the record note, the new source and the earlier source,
    /// and it is indexed like any other note, so a search finds the correction next to what it corrects.
    /// </summary>
    private List<(WriteResult, string)> RenderReconciliation(Data d)
    {
        var done = new List<(WriteResult, string)>();
        foreach (var e in d.Records.SelectMany(r => d.Entries[r.Id]).OrderBy(e => e.Id))
        {
            var key = ReconciliationKey(e.Id);
            if (store.GetArtifactByKey(key) is not null) continue;
            var r = d.Get(e.RecordId)!;
            var label = ReconciliationKinds.Label(e.Kind);
            var title = $"{label} - {r.Name}" + (e.Attribute is null ? "" : $" ({e.Attribute})");
            var rel = $"{Knowledge}/Reconciliation/{Day(e.CreatedAt)[..7]}/{Day(e.CreatedAt)} {NoteBuilder.SafeFileName(title, 90)} ({e.Id}).md";
            var ev = e.EvidenceId is { } eid ? d.Evidence[e.RecordId].FirstOrDefault(x => x.Id == eid) : null;
            var nb = new NoteBuilder()
                .Front("type", "reconciliation")
                .Front("mindora_id", key)
                .Front("mindora_kind", "reconciliation")
                .Front("reconciliation", e.Kind)
                .Front("record", $"[[{d.Paths[r.Id][..^3]}|{r.Name.Replace("|", "/")}]]")
                .Front("record_type", r.Type)
                .Front("attribute", e.Attribute ?? "")
                .Front("source", e.SourceRef)
                .Front("previous_source", e.PreviousSourceRef ?? "")
                .Front("verification", e.Verification)
                .Front("confidence", e.Confidence?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "")
                .Front("date", Day(e.CreatedAt))
                .Front("tags", new[] { "mindora/reconciliation", "mindora/reconciliation/" + e.Kind })
                .H1(title);
            nb.Callout(e.Verification == "needs-review" ? "warning" : "info", $"{label} · {e.Verification}",
                e.Explanation + "\nMindora wrote this note once and does not change it. The record and its earlier evidence were not overwritten or deleted.");
            nb.H2("Record");
            var recLines = new List<string> { $"{Link(d, r.Id)} ({TypeLabel(r.Type).ToLowerInvariant()})" };
            if (e.RelatedRecordId is { } rel2) recLines.Add($"possibly the same as {Link(d, rel2)}");
            nb.Bullets(recLines);
            nb.H2("Previous information");
            nb.Para(string.IsNullOrWhiteSpace(e.PreviousInfo) ? "*(none: nothing was recorded for this before)*" : e.PreviousInfo!);
            if (e.PreviousSourceRef is not null) nb.Para($"Source: {SourceLink(e.PreviousSourceRef)}");
            nb.H2("New information");
            nb.Para(string.IsNullOrWhiteSpace(e.NewInfo) ? "*(none)*" : e.NewInfo!);
            nb.Para($"Source: {SourceLink(e.SourceRef)}" + (ev is null ? "" : $" · said by {Who(ev.Speaker)} · {Day(ev.ObservedAt)}"));
            if (ev is not null) nb.Raw($"> {Quote(ev.Quote)}");
            nb.H2("Status");
            nb.Bullets([$"**type**: {label}", $"**verification**: {e.Verification}" + (ev?.Speaker == Speakers.Assistant ? " (written by an AI assistant: never verified on its own)" : ""),
                $"**confidence in the evidence**: {e.Confidence?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}", $"**date**: {Day(e.CreatedAt)}"]);
            var body = nb.Build();
            var (w, path) = notes.Publish(key, ReconciliationKind, title, rel, body, Fingerprints.ContentFingerprint(body), "reconciliation entry " + e.Id, []);
            if (w.Outcome is "created" or "unchanged")
            {
                using var c = store.Db.Open();
                Db.Exec(c, "UPDATE reconciliation_entries SET note_path=$p WHERE id=$id", ("$p", path), ("$id", e.Id));
            }
            done.Add((w, path));
        }
        return done;
    }

    /// <summary>A source reference as an Obsidian link when Mindora knows its note or file in the vault.</summary>
    private string SourceLink(string sourceRef)
    {
        if (sourceRef.StartsWith("conv:", StringComparison.Ordinal))
        {
            var parts = sourceRef.Split(':');
            if (parts.Length >= 3 && store.GetArtifactByKey(TranscriptPublisher.KeyFor(parts[1], parts[2])) is { } art)
                return $"[[{art.NotePath[..^3]}|{TranscriptPublisher.ProviderName(parts[1])}: {(art.Title ?? parts[2]).Replace("|", "/").Replace("]", ")")}" + (parts.Length >= 4 ? $", turn {parts[3]}" : "") + "]]";
            return sourceRef;
        }
        if (sourceRef.StartsWith("file:", StringComparison.Ordinal) && store.GetSourceByIdentity(sourceRef) is { Path: { } p } && vault.IsInside(p))
        {
            var rel = vault.ToRelative(p);
            return rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? $"[[{rel[..^3]}]]" : $"[[{rel}]]";
        }
        return sourceRef;
    }

    /// <summary>
    /// Writes a record note, keeping its "## My notes" section. The fingerprint stored for the note is the hash of its
    /// generated part, so an edit to "My notes" is never taken as an edit of the generated part; an edit above it is, and
    /// then the update is proposed instead of written.
    /// </summary>
    public (WriteResult Result, string Path) PublishRecord(string key, string title, string rel, string generated)
    {
        var art = store.GetArtifactByKey(key);
        if (art is { Status: "note-deleted" or "retired" })
            return (new WriteResult("skipped", art.NotePath, null, "You deleted this note; Mindora keeps the record and does not recreate it."), art.NotePath);
        var genHash = Fingerprints.Sha256(generated);
        var live = notes.LivePath(art);
        var path = live ?? rel;
        string myNotes = MyNotesPlaceholder;
        string? current = null;
        if (live is not null)
        {
            current = File.ReadAllText(vault.Resolve(live));
            var (curGen, curMine) = Split(current);
            if (curMine is not null) myNotes = curMine;
            var editedAbove = art is not null && art.Fingerprint.Length > 0 && Fingerprints.Sha256(curGen) != art.Fingerprint;
            if (!editedAbove && art?.Fingerprint == genHash) return (new WriteResult("unchanged", live, null, "Content identical."), live);
            var full = Join(generated, myNotes);
            if (editedAbove || !live.StartsWith(Knowledge + "/", StringComparison.OrdinalIgnoreCase))
            {
                var pid = writer.Propose("generated-note-update", live, current, full, $"Update of record note '{title}' that you edited", "knowledge record " + key, Core.Publishing.ChangeRisk.Substantial);
                return (new WriteResult("proposed", live, pid, "You edited the generated part of this note; the update is proposed for your approval."), live);
            }
            var w = writer.WriteGeneratedNote(live, full, "knowledge record " + key, Fingerprints.Sha256(current));
            if (w.Outcome is "updated" or "unchanged" or "dry-run") store.UpsertArtifact(key, RecordKind, title, live, Fingerprints.Sha256(full), genHash, w.Outcome == "dry-run" ? "planned" : "current");
            return (w, live);
        }
        var body = Join(generated, myNotes);
        var created = writer.WriteGeneratedNote(path, body, "knowledge record " + key, null);
        if (created.Outcome is "created" or "dry-run") store.UpsertArtifact(key, RecordKind, title, path, Fingerprints.Sha256(body), genHash, created.Outcome == "dry-run" ? "planned" : "current");
        return (created, path);
    }

    public static string Join(string generated, string myNotes) => generated.TrimEnd() + "\n\n" + MyNotesHeading + "\n\n" + myNotes.Trim() + "\n";

    /// <summary>Splits a note into its generated part and the text of its "## My notes" section (null when there is none).</summary>
    public static (string Generated, string? MyNotes) Split(string note)
    {
        var text = note.Replace("\r\n", "\n");
        var i = text.IndexOf("\n" + MyNotesHeading + "\n", StringComparison.Ordinal);
        if (i < 0 && text.EndsWith("\n" + MyNotesHeading, StringComparison.Ordinal)) i = text.Length - MyNotesHeading.Length - 1;
        if (i < 0) return (text, null);
        var gen = text[..i].TrimEnd() + "\n";
        var mine = text[(i + MyNotesHeading.Length + 1)..].Trim();
        return (gen, mine);
    }
}
