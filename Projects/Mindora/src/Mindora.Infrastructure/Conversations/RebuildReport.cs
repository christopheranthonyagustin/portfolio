using System.Text;

namespace Mindora.Infrastructure.Conversations;

/// <summary>Markdown report of a conversation rebuild (dry run or applied).</summary>
public static class RebuildReport
{
    public static string Render(IReadOnlyList<RebuildPlan> plans, string database, bool applied)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Conversation rebuild — {(applied ? "APPLIED" : "dry run (nothing changed)")}");
        sb.AppendLine();
        sb.AppendLine($"- Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine($"- Database: `{database}`");
        sb.AppendLine($"- Conversations: {plans.Count} — rebuild {plans.Count(p => p.Verdict == "rebuild")}, needs review {plans.Count(p => p.Verdict == "needs-review")}, unchanged {plans.Count(p => p.Verdict == "unchanged")}");
        sb.AppendLine($"- Captures (all stored versions): {plans.Sum(p => p.Captures)}; current turns now: {plans.Sum(p => p.CurrentTurns)}; distinct messages in the history: {plans.Sum(p => p.DistinctMessages)}");
        sb.AppendLine($"- Current turns after a rebuild of the \"rebuild\" conversations: {plans.Sum(p => p.Verdict == "rebuild" ? p.Turns.Count : p.CurrentTurns)}");
        sb.AppendLine();
        sb.AppendLine("A *capture* is one stored copy of a message as the page showed it. A *current turn* is the one copy per position that");
        sb.AppendLine("the transcript shows. A *distinct message* is a role + text (interface text such as \"2 minutes ago\" removed) seen at");
        sb.AppendLine("least once. Apply changes only turn numbers and version links of captures; text and history are kept, and the");
        sb.AppendLine("previous values are written to a manifest first. Only conversations marked **rebuild** are changed.");
        sb.AppendLine();
        sb.AppendLine("| Verdict | Conversation | Title | Captures | Current turns | Distinct messages | After rebuild | Transcript |");
        sb.AppendLine("|---|---|---|---:|---:|---:|---:|---|");
        foreach (var p in plans)
            sb.AppendLine($"| {p.Verdict} | {p.Provider}:{p.ConversationId} | {Cell(p.Title)} | {p.Captures} | {p.CurrentTurns} | {p.DistinctMessages} | {(p.Verdict == "rebuild" ? p.Turns.Count : p.CurrentTurns)} | {Cell(p.TranscriptAction)} |");
        foreach (var p in plans.Where(p => p.Verdict != "unchanged"))
        {
            sb.AppendLine();
            sb.AppendLine($"## {p.Provider}:{p.ConversationId} — {p.Verdict}");
            sb.AppendLine();
            if (p.Title is not null) sb.AppendLine($"- Title: {p.Title}");
            if (p.TranscriptPath is not null) sb.AppendLine($"- Transcript: `{p.TranscriptPath}` — {p.TranscriptAction}");
            foreach (var r in p.Reasons) sb.AppendLine($"- {r}");
            if (p.SameRoleNeighbours.Count > 0) sb.AppendLine($"- Same-role neighbours at position(s): {string.Join(", ", p.SameRoleNeighbours)}");
            sb.AppendLine();
            sb.AppendLine("| # | Role | First captured | Captures | Turn numbers seen | Start of text |");
            sb.AppendLine("|---:|---|---|---:|---|---|");
            foreach (var t in p.Turns)
                sb.AppendLine($"| {t.Position} | {t.Role} | {t.FirstSeen[..Math.Min(16, t.FirstSeen.Length)]} | {t.Captures} | {string.Join(",", t.IndexesSeen)} | {Cell(t.Preview)} |");
        }
        return sb.ToString();
    }

    private static string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ");
}
