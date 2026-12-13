using System.Text.RegularExpressions;

namespace Mindora.Core.Conversations;

/// <summary>Payload posted by the browser extension (visible page content only).</summary>
public sealed record CapturePayload
{
    public string SchemaVersion { get; init; } = "1";
    public string Provider { get; init; } = "";
    public string ConversationId { get; init; } = "";
    public string Url { get; init; } = "";
    public string? Title { get; init; }
    public string? Browser { get; init; }
    public string? ExtensionVersion { get; init; }
    /// <summary>Keys of all keyed turns visible on the page, in page order (optional; see <see cref="CapturedTurn.Key"/>).</summary>
    public List<string>? Order { get; init; }
    public List<CapturedTurn> Turns { get; init; } = [];
}

public sealed record CapturedTurn
{
    public int Index { get; init; }
    public string Role { get; init; } = "";
    public string Text { get; init; } = "";
    public bool Complete { get; init; } = true;
    public string? CapturedAt { get; init; }
    public List<CodeBlock> CodeBlocks { get; init; } = [];
    public List<string> Tables { get; init; } = [];
    public List<LinkRef> Links { get; init; } = [];
    public List<AttachmentRef> Attachments { get; init; } = [];
    /// <summary>Files, images, links and videos visible in the turn (optional; older extensions do not send it).</summary>
    public List<MediaRef>? Media { get; init; }
    /// <summary>
    /// Stable identity of the message on the page, sent when the page shows no turn number (signed-in ChatGPT renders only
    /// the messages near the scroll position, so page order is not a position). When present, Index is ignored: the
    /// receiver keeps the position it gave this key, and places a new key by its neighbours in the payload Order.
    /// </summary>
    public string? Key { get; init; }
}

public sealed record CodeBlock(string? Language, string Code);
public sealed record LinkRef(string Text, string Href);
public sealed record AttachmentRef(string Name, string? Kind, string? Url);
/// <summary>A reference shown in a turn: type file | image | link | youtube. The content is never fetched.</summary>
public sealed record MediaRef(string Type, string Name, string? Url, string? Note = null);

/// <summary>Conversation ids as the provider's address carries them (the extension uses the same rules).</summary>
public static partial class ConversationIds
{
    /// <summary>The conversation id in a provider page address, or null when the address has none or it is not a safe id.</summary>
    public static string? FromUrl(string provider, string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var path = u.AbsolutePath;
        var m = provider switch
        {
            // Whole path segment, decoded: local chats are /c/local-chatgpt%3A<uuid>.
            "chatgpt" => ChatGpt().Match(path),
            "claude" => Claude().Match(path),
            "gemini" => Gemini().Match(path),
            _ => Match.Empty
        };
        if (!m.Success) return null;
        string id;
        try { id = Uri.UnescapeDataString(m.Groups[1].Value); } catch (UriFormatException) { return null; }
        return id.Length is > 0 and <= 200 && CaptureValidation.IsSafeId(id) ? id : null;
    }

    [GeneratedRegex(@"/u?c/([^/]+)")] private static partial Regex ChatGpt();
    [GeneratedRegex(@"/chat/([A-Za-z0-9-]+)")] private static partial Regex Claude();
    [GeneratedRegex(@"/app/([A-Za-z0-9_-]+)")] private static partial Regex Gemini();
}

/// <summary>
/// Removes interface text that providers render around a message and that changes while the page is open (relative
/// timestamps such as "2 minutes ago", often doubled by a tooltip; Copy/Retry/Edit labels). Only whole lines at the start
/// or end of a turn are removed, so message text is never altered. Two captures that differ only in such text are the same
/// version of a turn.
/// </summary>
public static partial class TurnText
{
    public static string Normalize(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && (lines[^1].Trim().Length == 0 || UiLine().IsMatch(lines[^1].Trim()))) lines.RemoveAt(lines.Count - 1);
        while (lines.Count > 0 && (lines[0].Trim().Length == 0 || UiLine().IsMatch(lines[0].Trim()))) lines.RemoveAt(0);
        // A screen-reader label ahead of the message (Gemini: a hidden heading "You said <preview…>"; ChatGPT: "You said:").
        // Only the first line, only when it is that label, and only when the message goes on after it.
        if (lines.Count > 1 && SpeakerLabel().IsMatch(lines[0].Trim()))
        {
            lines.RemoveAt(0);
            while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
        }
        return string.Join("\n", lines).Trim();
    }

    [GeneratedRegex(@"^(?:#{1,6}\s*(?:You said|Gemini said|ChatGPT said|Claude said)\b.*|(?:You said|Gemini said|ChatGPT said|Claude said):?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SpeakerLabel();

    [GeneratedRegex(@"^(?:(?:(?:just now|now|yesterday|today|\d{1,3}\s*(?:s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|weeks?|mo|months?|y|years?)\s+ago)\s*){1,3}|(?:copy|copied!?|copy code|retry|edit|share|regenerate|good response|bad response|give positive feedback|give negative feedback|read aloud|more actions|read memory|searched the web|searched project knowledge))$", RegexOptions.IgnoreCase)]
    private static partial Regex UiLine();
}

public static partial class CaptureValidation
{
    public static readonly string[] Providers = ["chatgpt", "claude", "gemini"];

    /// <summary>Validates a capture payload. Returns null when valid, otherwise the reason.</summary>
    public static string? Validate(CapturePayload p, int maxTurnChars = 400_000)
    {
        if (!Providers.Contains(p.Provider)) return $"Unknown provider '{p.Provider}'.";
        if (string.IsNullOrWhiteSpace(p.ConversationId) || p.ConversationId.Length > 200 || !SafeId().IsMatch(p.ConversationId)) return "Invalid conversation id.";
        if (!Uri.TryCreate(p.Url, UriKind.Absolute, out var u) || u.Scheme != "https") return "URL must be an absolute https URL.";
        var host = u.Host.ToLowerInvariant();
        var hostOk = p.Provider switch
        {
            "chatgpt" => host is "chatgpt.com" or "chat.openai.com",
            "claude" => host is "claude.ai",
            "gemini" => host is "gemini.google.com",
            _ => false
        };
        if (!hostOk) return $"URL host '{host}' does not belong to provider '{p.Provider}'.";
        if (p.Turns.Count == 0 || p.Turns.Count > 2000) return "Turn count out of range.";
        foreach (var t in p.Turns)
        {
            if (t.Role is not ("user" or "assistant")) return $"Invalid role '{t.Role}'.";
            if (t.Index < 0 || t.Index > 100_000) return "Turn index out of range.";
            if (t.Text.Length > maxTurnChars) return "Turn text too large.";
            if (t.Attachments.Any(a => a.Name.Length > 500)) return "Attachment name too long.";
            if (t.Media is { } media)
            {
                if (media.Count > 500) return "Too many media references in one turn.";
                if (media.Any(m => m.Type is not ("file" or "image" or "link" or "youtube"))) return "Invalid media type.";
                if (media.Any(m => (m.Name?.Length ?? 0) > 500 || (m.Url?.Length ?? 0) > 4000 || (m.Note?.Length ?? 0) > 500)) return "Media reference too long.";
            }
        }
        if (p.Turns.Any(t => t.Key is not null && !TurnKey().IsMatch(t.Key))) return "Invalid turn key.";
        if (p.Order is { } order && (order.Count > 4000 || order.Any(k => k is null || !TurnKey().IsMatch(k)))) return "Invalid turn order.";
        if (p.Turns.Where(t => t.Key is not null).GroupBy(t => t.Key).Any(g => g.Count() > 1)) return "Duplicate turn key in one payload.";
        if (p.Turns.Where(t => t.Key is null).GroupBy(t => (t.Index, t.Role)).Any(g => g.Count() > 1)) return "Duplicate turn index/role in one payload.";
        return null;
    }

    /// <summary>Conversation ids: letters, digits, '_', '-', ':' and '.' (local ChatGPT chats are "local-chatgpt:&lt;uuid&gt;").</summary>
    public static bool IsSafeId(string id) => SafeId().IsMatch(id);

    [GeneratedRegex(@"^[A-Za-z0-9_\-:.]+$")]
    private static partial Regex SafeId();

    /// <summary>Turn keys: the page's message key plus ":user" or ":assistant".</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_\-:.]{1,170}$")]
    private static partial Regex TurnKey();
}

public enum ArtifactKind
{
    LearningRecord,
    TechnicalArtifact,
    DecisionRecord,
    ProjectHistory,
    Research,
    Workflow,
    NotUseful
}

public sealed record Classification(ArtifactKind Kind, string Reason, string? Project, IReadOnlyList<string> Topics);

/// <summary>Deterministic conversation classifier (an optional LLM can refine the title/summary, never the policy).</summary>
public static partial class ConversationClassifier
{
    public static Classification Classify(IReadOnlyList<(string Role, string Text)> turns, IReadOnlyCollection<string> knownProjects)
    {
        var all = string.Join("\n", turns.Select(t => t.Text));
        var user = string.Join("\n", turns.Where(t => t.Role == "user").Select(t => t.Text));
        var assistantChars = turns.Where(t => t.Role == "assistant").Sum(t => t.Text.Length);
        var lower = all.ToLowerInvariant();
        var topics = Topics(all);

        if (turns.Count < 2 || assistantChars < 200)
            return new(ArtifactKind.NotUseful, "Too short to contain reusable knowledge (fewer than two turns or a very short answer).", null, topics);
        if (Chitchat().IsMatch(user.Trim()) && assistantChars < 600)
            return new(ArtifactKind.NotUseful, "Small talk.", null, topics);

        var project = knownProjects.Where(p => p.Length >= 3)
            .OrderByDescending(p => p.Length)
            .FirstOrDefault(p => Regex.IsMatch(all, @"(?<![\p{L}\p{N}])" + Regex.Escape(p) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase));

        var codeFences = Regex.Matches(all, "```").Count / 2;
        var decision = Decision().Matches(lower).Count;
        var learning = Learning().Matches(user.ToLowerInvariant()).Count;
        var workflow = Workflow().Matches(lower).Count;
        var research = Research().Matches(user.ToLowerInvariant()).Count;

        if (decision >= 2) return new(ArtifactKind.DecisionRecord, $"Contains {decision} decision cue(s).", project, topics);
        if (project is not null && (codeFences > 0 || decision > 0)) return new(ArtifactKind.ProjectHistory, $"Discusses project '{project}'.", project, topics);
        if (codeFences >= 1) return new(ArtifactKind.TechnicalArtifact, $"Contains {codeFences} code block(s).", project, topics);
        if (workflow >= 2) return new(ArtifactKind.Workflow, "Step-by-step procedure.", project, topics);
        if (learning >= 1) return new(ArtifactKind.LearningRecord, "User is learning a concept (explain/how/what is).", project, topics);
        if (research >= 1) return new(ArtifactKind.Research, "Research / comparison question.", project, topics);
        if (project is not null) return new(ArtifactKind.ProjectHistory, $"Mentions project '{project}'.", project, topics);
        return new(ArtifactKind.Research, "General substantive discussion.", project, topics);
    }

    public static string FolderFor(ArtifactKind k, string? project) => k switch
    {
        ArtifactKind.LearningRecord => "Learning",
        ArtifactKind.TechnicalArtifact => "Technical",
        ArtifactKind.DecisionRecord => project is null ? "Decisions" : $"Projects/{project}",
        ArtifactKind.ProjectHistory => $"Projects/{project ?? "Unassigned"}",
        ArtifactKind.Workflow => "Workflows",
        _ => "Research"
    };

    public static IReadOnlyList<string> Topics(string text)
    {
        var known = new[]
        {
            "c#", ".net", "asp.net", "sql", "sqlite", "postgres", "python", "javascript", "typescript", "react", "docker", "kubernetes", "azure", "aws",
            "rag", "llm", "embedding", "qdrant", "ollama", "obsidian", "git", "powershell", "api", "security", "testing", "devops", "agile", "scrum",
            "project management", "shopify", "excel", "power bi", "machine learning", "networking", "linux", "windows"
        };
        var lower = text.ToLowerInvariant();
        return known.Where(k => Regex.IsMatch(lower, @"(?<![a-z0-9])" + Regex.Escape(k) + @"(?![a-z0-9])")).Take(8).ToList();
    }

    [GeneratedRegex(@"^(hi|hello|hey|thanks|thank you|ok|okay|cool|good (morning|night))[.!?\s]*$", RegexOptions.IgnoreCase)] private static partial Regex Chitchat();
    [GeneratedRegex(@"\b(we decided|i decided|decision|chose|choose between|go with|trade-?off|adr|selected|recommend(ed)? option)\b")] private static partial Regex Decision();
    [GeneratedRegex(@"\b(explain|what is|what are|how does|how do|why does|teach me|learn|understand|difference between|eli5)\b")] private static partial Regex Learning();
    [GeneratedRegex(@"\b(step \d|steps?:|first,|then,|finally,|checklist|procedure|workflow|runbook)\b")] private static partial Regex Workflow();
    [GeneratedRegex(@"\b(compare|research|options for|best way|alternatives|pros and cons|which is better)\b")] private static partial Regex Research();
}
