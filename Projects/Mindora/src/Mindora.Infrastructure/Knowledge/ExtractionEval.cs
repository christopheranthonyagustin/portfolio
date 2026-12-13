using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mindora.Core;
using Mindora.Core.Conversations;
using Mindora.Core.Knowledge;
using Mindora.Infrastructure.Conversations;

namespace Mindora.Infrastructure.Knowledge;

public sealed record GoldFact(List<string> Types, List<string> Names);
public sealed record GoldConversation(string Provider, string Id, string Title, List<GoldFact> Facts);
public sealed record GoldSet(string About, List<GoldConversation> Conversations);

/// <summary>
/// Measures extraction against a hand-checked gold set: runs the extractor and the validator on each conversation (nothing
/// is written to records), and scores precision (accepted facts that match a gold fact) and recall (gold facts found).
/// A prediction matches a gold fact when its type is acceptable and its name equals a gold name, or one contains the other
/// as whole words. Unmatched predictions are listed for a hand check, since the gold set can miss real facts.
/// </summary>
public sealed class ExtractionEval(CaptureService captures, KnowledgeExtractor extractor, IChatModel chat)
{
    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    public static GoldSet Load(string path) => JsonSerializer.Deserialize<GoldSet>(File.ReadAllText(path), Read)!;

    /// <summary>The raw model candidates of the last run (JSON), so the validator can be re-scored without calling the model again.</summary>
    public string Candidates { get; private set; } = "[]";

    public static bool Matches(string type, string name, GoldFact g)
    {
        if (!g.Types.Contains(type)) return false;
        var k = " " + FactValidator.NameKey(name) + " ";
        return g.Names.Select(n => " " + FactValidator.NameKey(n) + " ").Any(n => n == k || k.Contains(n, StringComparison.Ordinal) || n.Contains(k, StringComparison.Ordinal));
    }

    /// <param name="saved">Candidates of an earlier run (the .candidates.json file): re-scores the validator without calling the model.</param>
    public async Task<string> RunAsync(GoldSet gold, string model, CancellationToken ct, string? saved = null)
    {
        var sb = new StringBuilder();
        var rows = new List<string>();
        var fps = new List<string>();
        var fns = new List<string>();
        var rejectReasons = new Dictionary<string, int>();
        int tp = 0, fp = 0, goldTotal = 0, found = 0, rawTp = 0, rawTotal = 0, rawFound = 0, calls = 0, parseErrors = 0, assistantAbout = 0, recovered = 0, reattributed = 0, recoveredTp = 0;
        var clock = Stopwatch.StartNew();
        var dump = new List<object>();
        foreach (var conv in gold.Conversations)
        {
            var turns = captures.CurrentTurns(conv.Provider, conv.Id).Select(r => new SourceTurn(r.Index, r.Role, TurnText.Normalize(r.Text))).ToList();
            if (turns.Count == 0) { rows.Add($"| {conv.Provider} | {Cell(conv.Title)} | — | not in this database | | | | |"); continue; }
            var t0 = clock.Elapsed;
            var (cands, n, errs) = saved is null ? await extractor.ExtractAsync(turns, ct) : (Saved(saved, conv), 0, 0);
            calls += n; parseErrors += errs;
            var (ok, bad) = FactValidator.Validate(cands, turns);
            dump.Add(new { conv.Provider, conv.Id, candidates = cands });
            foreach (var r in bad) rejectReasons[Reason(r.Reason)] = rejectReasons.GetValueOrDefault(Reason(r.Reason)) + 1;
            assistantAbout += bad.Count(r => r.Reason == "assistant text is not evidence about you");
            recovered += ok.Count(f => f.QuoteRecovered); reattributed += ok.Count(f => f.Reattributed);
            recoveredTp += ok.Where(f => f.QuoteRecovered).GroupBy(f => (f.Type, f.NameKey)).Count(g => conv.Facts.Any(x => Matches(g.Key.Type, g.First().Name, x)));
            // One prediction per (type, name): the same fact from several turns is one fact.
            var preds = ok.GroupBy(f => (f.Type, f.NameKey)).Select(g => g.First()).ToList();
            var rawPreds = cands.Where(c => RecordTypes.All.Contains((c.Type ?? "").Trim().ToLowerInvariant()) && !string.IsNullOrWhiteSpace(c.Name))
                .GroupBy(c => (T: c.Type.Trim().ToLowerInvariant(), K: FactValidator.NameKey(c.Name))).Select(g => (g.Key.T, Name: g.First().Name)).ToList();
            int cTp = 0, cFp = 0;
            foreach (var p in preds)
            {
                if (conv.Facts.Any(g => Matches(p.Type, p.Name, g))) cTp++;
                else { cFp++; fps.Add($"| {conv.Provider} | {Cell(conv.Title)} | {p.Type} | {Cell(p.Name)} | {p.Speaker} #{p.TurnIndex} | {Cell(Trim(p.Quote, 90))} |"); }
            }
            rawTotal += rawPreds.Count;
            rawTp += rawPreds.Count(p => conv.Facts.Any(g => Matches(p.T, p.Name, g)));
            var cFound = 0;
            foreach (var g in conv.Facts)
            {
                if (preds.Any(p => Matches(p.Type, p.Name, g))) cFound++;
                else fns.Add($"| {conv.Provider} | {Cell(conv.Title)} | {string.Join("/", g.Types)} | {Cell(g.Names[0])} |");
                if (rawPreds.Any(p => Matches(p.T, p.Name, g))) rawFound++;
            }
            tp += cTp; fp += cFp; goldTotal += conv.Facts.Count; found += cFound;
            rows.Add($"| {conv.Provider} | {Cell(conv.Title)} | {turns.Count} | {cands.Count} | {ok.Count} | {bad.Count} | {cTp}/{preds.Count} | {cFound}/{conv.Facts.Count} | {(clock.Elapsed - t0).TotalSeconds:0}s |");
        }
        Candidates = JsonSerializer.Serialize(dump, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        double P(int a, int b) => b == 0 ? 0 : 100.0 * a / b;
        sb.AppendLine($"# Extraction evaluation — {model}");
        sb.AppendLine();
        sb.AppendLine($"- Run: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC; extractor {KnowledgeExtractor.Version}; {gold.Conversations.Count} conversations; {calls} model calls; {parseErrors} unparseable replies; {clock.Elapsed.TotalMinutes:0.0} min");
        sb.AppendLine($"- Gold set: {goldTotal} hand-checked facts. {gold.About}");
        sb.AppendLine();
        sb.AppendLine("| Measure | Value |");
        sb.AppendLine("|---|---:|");
        sb.AppendLine($"| **Precision** (accepted facts that match a gold fact) | **{P(tp, tp + fp):0.0}%** ({tp}/{tp + fp}) |");
        sb.AppendLine($"| **Recall** (gold facts found among accepted facts) | **{P(found, goldTotal):0.0}%** ({found}/{goldTotal}) |");
        sb.AppendLine($"| Model alone, before validation: precision | {P(rawTp, rawTotal):0.0}% ({rawTp}/{rawTotal}) |");
        sb.AppendLine($"| Model alone, before validation: recall | {P(rawFound, goldTotal):0.0}% ({rawFound}/{goldTotal}) |");
        sb.AppendLine($"| Candidates rejected for crediting the assistant's words to you | {assistantAbout} |");
        sb.AppendLine($"| Accepted with the quote recovered from the source (model did not copy it exactly) | {recovered} ({recoveredTp} matching gold) |");
        sb.AppendLine($"| Accepted with the speaker corrected from the source | {reattributed} |");
        sb.AppendLine();
        sb.AppendLine("Rejections by reason:");
        sb.AppendLine();
        foreach (var (k, v) in rejectReasons.OrderByDescending(kv => kv.Value)) sb.AppendLine($"- {k}: {v}");
        sb.AppendLine();
        sb.AppendLine("## Per conversation");
        sb.AppendLine();
        sb.AppendLine("| Provider | Conversation | Turns | Candidates | Accepted | Rejected | Correct/predicted | Found/gold | Time |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in rows) sb.AppendLine(r);
        sb.AppendLine();
        sb.AppendLine("## Accepted facts not in the gold set (to check by hand)");
        sb.AppendLine();
        sb.AppendLine("| Provider | Conversation | Type | Name | Quoted from | Quote |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var r in fps) sb.AppendLine(r);
        sb.AppendLine();
        sb.AppendLine("## Gold facts not found");
        sb.AppendLine();
        sb.AppendLine("| Provider | Conversation | Types | Name |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var r in fns) sb.AppendLine(r);
        return sb.ToString();
    }

    private static List<CandidateFact> Saved(string json, GoldConversation conv)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.GetProperty("Provider").GetString() == conv.Provider && e.GetProperty("Id").GetString() == conv.Id)
                return e.GetProperty("candidates").Deserialize<List<CandidateFact>>() ?? [];
        return [];
    }

    private static string Reason(string r) => r.StartsWith("quote is from the", StringComparison.Ordinal) ? "speaker does not match the quoted turn"
        : r.StartsWith("unknown type", StringComparison.Ordinal) ? "unknown type" : r;
    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    private static string Cell(string s) => s.Replace("|", "\\|").Replace("\n", " ");
}
