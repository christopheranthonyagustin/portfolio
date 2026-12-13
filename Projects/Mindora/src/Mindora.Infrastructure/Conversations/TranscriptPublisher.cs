using System.Text.Json;
using System.Text.RegularExpressions;
using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Conversations;

public sealed record TranscriptResult(string Outcome, string? NotePath, string Reason);

/// <summary>
/// Evidence transcripts: every captured conversation, useful or not, gets one note with its full text at
/// &lt;KnowledgeFolder&gt;/Evidence/Conversations/&lt;Provider&gt;/YYYY-MM-DD &lt;title&gt;.md. Nothing is truncated or summarized.
/// Re-settling updates the note in place; a note the user edited is never overwritten (the update becomes a proposal),
/// a note the user deleted is not recreated, and a note the user moved is followed by its mindora_id.
/// Files, images and videos are listed as references with what could not be read; nothing claims content that was not captured.
/// </summary>
public sealed partial class TranscriptPublisher(Store store, CaptureService captures, GeneratedNotes notes, VaultPaths vault, MindoraOptions options)
{
    public const string ArtifactKindName = "ConversationTranscript";
    public const string MindoraKind = "conversation-transcript";

    public static string KeyFor(string provider, string conversationId) => $"conversation:transcript:{provider}:{conversationId}";

    public TranscriptResult Publish(string provider, string conversationId)
    {
        var turns = captures.CurrentTurns(provider, conversationId);
        if (turns.Count == 0) return new("skipped", null, "No complete turns captured.");
        var info = captures.Conversation(provider, conversationId);
        var key = KeyFor(provider, conversationId);
        var title = TitleFor(info?.Title, turns);
        var body = Build(provider, conversationId, info, turns, title, key, store.AttachmentsFor(provider, conversationId));
        var folder = options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/Evidence/Conversations/" + ProviderName(provider);
        var firstSeen = Date(info?.FirstSeen ?? turns.Min(t => t.CapturedAt)!);
        var path = UniquePath(folder, $"{firstSeen} {title}", key);
        var (result, rel) = notes.Publish(key, ArtifactKindName, title, path, body, Fingerprints.ContentFingerprint(body),
            $"conversation transcript {provider}:{conversationId}", [($"conversation:{provider}:{conversationId}", "conversation")]);
        store.Audit("conversation.transcript", $"{provider}:{conversationId}", new { result.Outcome, path = rel, turns = turns.Count });
        return new(result.Outcome, rel, result.Reason);
    }

    /// <summary>The transcript note for these turns (pure: the same captures always give the same note).</summary>
    public static string Build(string provider, string conversationId, CaptureService.ConversationInfo? info, List<CaptureService.TurnRow> turns, string title, string key, IReadOnlyList<(string File, string? Note)>? files = null)
    {
        var url = info?.Url ?? turns.Last().Url;
        var first = info?.FirstSeen ?? turns.Min(t => t.CapturedAt)!;
        var last = info?.LastActivity ?? turns.Max(t => t.CapturedAt)!;
        var perTurn = turns.Select(t => (Turn: t, Refs: References(t))).ToList();
        files ??= [];
        var limitations = Limitations(turns, perTurn.SelectMany(p => p.Refs.Select(r => (p.Turn, r))).ToList(), files.Count);

        var nb = new NoteBuilder()
            .Front("type", "conversation")
            .Front("mindora_id", key)
            .Front("mindora_kind", MindoraKind)
            .Front("provider", provider)
            .Front("conversation_id", conversationId)
            .Front("url", url)
            .Front("first_seen", first)
            .Front("last_seen", last)
            .Front("turn_count", turns.Count)
            .Front("limitations", limitations)
            .Front("source", provider)
            .Front("evidence_status", NoteBuilder.StatusLabel(EvidenceStatus.AiGeneratedSuggestion))
            .Front("tags", new[] { "mindora/conversation", "mindora/evidence" })
            .H1(title)
            .Callout("note", "Provenance",
                $"Full transcript of a {ProviderName(provider)} conversation ([open original]({url})), {turns.Count} captured turn(s), first seen {first}, last seen {last}.\n" +
                "Evidence record: the visible text exactly as captured by the Mindora browser extension. Answers are AI-generated and not independently verified.");
        nb.H2("Limitations");
        nb.Bullets(limitations);

        var allRefs = perTurn.SelectMany(p => p.Refs.Select(r => (p.Turn, r))).ToList();
        if (allRefs.Count > 0)
        {
            nb.H2("Attachments and media (referenced only)");
            nb.Bullets(allRefs.Select(x => $"Turn {x.Turn.Index} ({Who(x.Turn.Role, provider)}): {Describe(x.r)}"));
        }

        if (files.Count > 0)
        {
            // Files the extension read when they were attached to this chat: copied to the vault, their text extracted and indexed.
            nb.H2("Attached files (content ingested)");
            nb.Bullets(files.Select(f => $"[[{f.File}]]" + (f.Note is null ? "" : $" · note [[{f.Note[..f.Note.LastIndexOf('.')]}]]") + " · text extracted and indexed"));
        }

        nb.H2("Transcript");
        foreach (var (t, refs) in perTurn)
        {
            var when = t.CapturedAt.Length >= 16 ? t.CapturedAt[..16].Replace('T', ' ') : t.CapturedAt;
            nb.H3($"{Who(t.Role, provider)} · turn {t.Index} · {when}" + (t.Version > 1 ? $" · version {t.Version}" : ""));
            // Turns stored by older extensions may still carry interface text ("12 hours ago", "Read memory"); it is left out
            // here only. The raw capture in Mindora is unchanged.
            var shown = TurnText.Normalize(t.Text);
            if (shown.Length > 0) nb.Raw(shown);
            else nb.Para("*(no text: this turn holds only attachments or media)*");
            if (refs.Count > 0) nb.Bullets(refs.Select(r => "📎 " + Describe(r)));
        }
        return nb.Build();
    }

    private static List<string> Limitations(List<CaptureService.TurnRow> turns, List<(CaptureService.TurnRow Turn, MediaRef Ref)> refs, int ingestedFiles = 0)
    {
        var l = new List<string>
        {
            ingestedFiles > 0
                ? $"Captured from the visible page: hidden reasoning, collapsed tool output, images and videos are not included. {ingestedFiles} attached file(s) were received separately; their content is in the files listed under Attached files, not in this transcript."
                : "Captured from the visible page: hidden reasoning, collapsed tool output and the content of files, images and videos are not included."
        };
        var indexes = turns.Select(t => t.Index).Distinct().OrderBy(i => i).ToList();
        if (indexes.Count > 0 && indexes[0] > 0) l.Add($"Turns before {indexes[0]} were not captured (for example not rendered on the page while it was open).");
        var gaps = new List<string>();
        for (var i = 1; i < indexes.Count; i++)
            if (indexes[i] - indexes[i - 1] > 1) gaps.Add(indexes[i] - indexes[i - 1] == 2 ? $"{indexes[i - 1] + 1}" : $"{indexes[i - 1] + 1}–{indexes[i] - 1}");
        if (gaps.Count > 0) l.Add($"Turn(s) {string.Join(", ", gaps)} were not captured; the transcript has gaps there.");
        var revised = turns.Count(t => t.Version > 1);
        if (revised > 0) l.Add($"{revised} turn(s) were regenerated or edited; the latest visible version is shown and earlier versions are kept in Mindora.");
        foreach (var (t, r) in refs.Where(x => x.Ref.Type != "link"))
            l.Add($"{Label(r.Type)} \"{r.Name}\" (turn {t.Index}) is referenced only; its content was not ingested{(r.Note is null ? "" : $" ({r.Note})")}.");
        var links = refs.Count(x => x.Ref.Type == "link");
        if (links > 0) l.Add($"{links} link(s) are listed; the linked pages were not fetched.");
        return l;
    }

    /// <summary>All references of a turn: media sent by the extension, plus attachments and links stored without media.</summary>
    private static List<MediaRef> References(CaptureService.TurnRow t)
    {
        var media = Parse<List<MediaRef>>(t.MediaJson) ?? [];
        var list = new List<MediaRef>(media);
        foreach (var a in Parse<List<AttachmentRef>>(t.AttachmentsJson) ?? [])
            if (!list.Any(m => m.Type == "file" && m.Name == a.Name)) list.Add(new("file", a.Name, a.Url));
        foreach (var l in Parse<List<LinkRef>>(t.LinksJson) ?? [])
            if (!list.Any(m => m.Url == l.Href)) list.Add(new(IsYouTube(l.Href) ? "youtube" : "link", l.Text.Length > 0 ? l.Text : l.Href, l.Href));
        return list.Where(m => m.Name.Trim().Length > 0 || m.Url is not null).ToList();
    }

    private static T? Parse<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json); } catch (JsonException) { return null; }
    }

    private static bool IsYouTube(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var u) && (u.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase));

    private static string Describe(MediaRef r)
    {
        var name = r.Name.Replace("[", "(").Replace("]", ")");
        var target = r.Url is null ? name : $"[{name}]({r.Url})";
        var status = r.Type == "link" ? "page not fetched" : "referenced only, content not ingested";
        return $"{Label(r.Type)}: {target} — {status}{(r.Note is null ? "" : $" ({r.Note})")}";
    }

    private static string Label(string type) => type switch { "file" => "File", "image" => "Image", "youtube" => "YouTube video", _ => "Link" };
    private static string Who(string role, string provider) => role == "user" ? "You" : ProviderName(provider);
    public static string ProviderName(string p) => p switch { "chatgpt" => "ChatGPT", "claude" => "Claude", "gemini" => "Gemini", _ => p };
    private static string Date(string iso) => iso.Length >= 10 ? iso[..10] : DateTime.UtcNow.ToString("yyyy-MM-dd");

    public static string TitleFor(string? conversationTitle, List<CaptureService.TurnRow> turns)
    {
        var candidates = new[] { conversationTitle }.Concat(turns.Select(t => t.Title));
        var pageTitle = candidates.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && !GenericTitle().IsMatch(t!.Trim()));
        if (pageTitle is not null) return NoteBuilder.SafeFileName(ProviderSuffix().Replace(pageTitle, ""), 80);
        var q = turns.FirstOrDefault(t => t.Role == "user")?.Text ?? "Conversation";
        var one = Regex.Replace(q, @"\s+", " ").Trim();
        return NoteBuilder.SafeFileName(one.Length > 70 ? one[..70] : one, 70);
    }

    private string UniquePath(string folder, string name, string key)
    {
        var rel = $"{folder}/{NoteBuilder.SafeFileName(name)}.md";
        var full = vault.Resolve(rel);
        if (!File.Exists(full) || Core.Obsidian.ObsidianParser.Parse(File.ReadAllText(full)).MindoraId == key) return rel;
        return $"{folder}/{NoteBuilder.SafeFileName(name, 80)} ({Fingerprints.Sha256(key)[..6]}).md";
    }

    [GeneratedRegex(@"^(ChatGPT|Claude|Gemini|Google Gemini|New chat)$", RegexOptions.IgnoreCase)] private static partial Regex GenericTitle();
    [GeneratedRegex(@"\s*[-|]\s*(ChatGPT|Claude|Gemini|Google Gemini)\s*$", RegexOptions.IgnoreCase)] private static partial Regex ProviderSuffix();
}
