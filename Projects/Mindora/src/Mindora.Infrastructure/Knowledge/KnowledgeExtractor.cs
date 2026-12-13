using System.Text;
using System.Text.Json;
using Mindora.Core;
using Mindora.Core.Knowledge;
using Mindora.Core.Options;

namespace Mindora.Infrastructure.Knowledge;

/// <summary>
/// Asks the local model for candidate facts, one window of the conversation at a time. Everything it returns is only a
/// candidate: <see cref="FactValidator"/> decides what is kept.
/// </summary>
public sealed class KnowledgeExtractor(IChatModel chat, MindoraOptions options)
{
    public const string Version = "kx-1";

    /// <summary>Version of the document prompt (<see cref="DocumentSystem"/>); recorded on each document extraction run.</summary>
    public const string DocumentVersion = "kd-1";
    public const string AiAssistantTranscriptVersion = "ka-1";

    public const string DocumentSystem = """
        You extract facts from ONE document that belongs to the USER's knowledge base: a CV, a certificate, a note, an email,
        a message or a work document. The document text is given in numbered parts marked "document".
        Reply with JSON only: {"facts":[{"type":"...","name":"...","claim":"...","quote":"...","speaker":"document","attributes":{}}]}

        type is one of:
        - employment: a job of the user. attributes: organization, role, start, end.
        - certification: a certificate, course or badge the user completed. attributes: issuer, date, skill, expires.
        - project: a named project. attributes: status, role, start, end.
        - skill: a technology, tool, language or method the user has or uses. name = the technology.
        - organization: a company, school or institution. attributes: kind, location.
        - person: a named person the user works or corresponds with. attributes: role, organization.
        - opportunity: a job opening, offer, bid or deal. attributes: organization, role, status, deadline.
        - decision: a decision that was made. attributes: date, status.
        - research: a study, investigation or analysis. attributes: status.
        - task: a task, action item or to-do. attributes: status, due.
        - document: a named document, report or file. attributes: date, version.
        - achievement: something the user accomplished. attributes: date.
        - learning: a subject the user studied. topic: a technical topic the document explains.
        - profile: a personal fact about the user. name = the field (e.g. "location"); attributes.value = the value as written.

        Rules:
        - quote: copy 8 to 300 characters EXACTLY from ONE part of the document. Do not change any word.
        - speaker is always "document".
        - The name must appear in the quote. Every attribute value must appear in the quote.
        - If the document corrects, replaces or ends something ("correction:", "no longer", "expired", "left"), still
          report the fact with the value the document gives; do not decide which value is right.
        - At most 15 facts per part. If there are none, reply {"facts":[]}.
        """;

    /// <summary>Assistant answers are long and mostly not about the owner; only their start is sent (quotes from it still match).</summary>
    public const int AssistantChars = 1500;

    public const string System = """
        You extract facts about the USER (the person chatting) from a conversation between the user and an AI assistant.
        Reply with JSON only: {"facts":[{"type":"...","name":"...","claim":"...","quote":"...","speaker":"user|assistant","signal":"...","project":"...","attributes":{}}]}

        type is one of:
        - skill: a technology, tool, language, method or practice the user uses, works with or asks about. name = the technology (e.g. "SQLite", "Python").
        - project: a named project the user works on. name = the project's name.
        - employment: the user's job. attributes: organization, role, start, end.
        - certification: a certificate the user holds or studies for. attributes: issuer, date.
        - learning: something the user is studying or learned. name = the subject.
        - topic: a technical topic discussed in depth. name = the topic.
        - achievement: something the user accomplished.
        - activity: something the user did (an event, a task).
        - profile: a personal fact the user states about themselves. name = the field (e.g. "location"); attributes.value = the value as written.
        - artifact: a document or file the user made.

        For a skill, signal is one of: question (the user asks about it), mention, structured (the user follows a course,
        tutorial or exercise), practice (the user shows their own code, commands or results), project-use (the user uses it
        in a named project; then set "project").

        List EVERY technology, tool, product, AI service, named project and technical topic the user mentions or asks about,
        plus any fact the user states about their work, studies or life.

        Rules:
        - quote: copy 8 to 300 characters EXACTLY from ONE message. Do not change any word.
        - speaker: who wrote the quoted message ("user" or "assistant").
        - Facts about the user (skill, project, employment, certification, achievement, activity, profile) must quote the user's own message.
        - The name must appear in the quote.
        - At most 15 facts. If there are none, reply {"facts":[]}.
        """;

    public const string AiAssistantTranscriptSystem = """
        You extract candidate knowledge from a structured AI Assistant session transcript. Each numbered part contains
        turns marked user, meeting-participant, assistant-suggestion, or assistant-answer. Preserve those roles exactly.
        Reply with JSON only: {"facts":[{"type":"...","name":"...","claim":"...","quote":"...","speaker":"user|participant|assistant","signal":"...","project":"...","attributes":{}}]}

        Facts about the owner (skills, projects, employment, certifications, achievements, activities, profile) must be
        supported by the user's own words. AI answers and suggestions are never evidence about the owner. Meeting
        participants are never the owner. Do not extract a decision from an AI suggestion or a participant statement as
        a confirmed decision. Recommendations, ideas, research, topics, people and organizations may be candidates only
        when directly supported by the quoted turn; they remain unverified evidence.
        Copy an exact 8 to 300 character quote from one turn. Never combine speakers or infer a missing speaker.
        """;

    /// <summary>Candidate facts for the whole source, plus the number of model calls and parse failures.</summary>
    public async Task<(List<CandidateFact> Facts, int Calls, int ParseErrors)> ExtractAsync(IReadOnlyList<SourceTurn> turns, CancellationToken ct, string? system = null)
    {
        var facts = new List<CandidateFact>();
        int calls = 0, errors = 0, failed = 0;
        foreach (var window in Windows(turns, Math.Max(1000, options.Knowledge.WindowChars)))
        {
            var prompt = (system is null ? "Conversation:\n\n" : "Document:\n\n") + Mindora.Core.Security.UntrustedContent.Clean(window).Text + "\n\nExtract the facts as JSON.";
            calls++;
            string? raw = null;
            // A model error on one window (Ollama answers 500 now and then) is retried once, then counted and skipped.
            for (var attempt = 0; attempt < 2 && raw is null; attempt++)
            {
                try
                {
                    raw = chat is IJsonChatModel json
                        ? await json.CompleteJsonAsync(system ?? System, prompt, ct, 1500, string.IsNullOrWhiteSpace(options.Knowledge.ExtractionModel) ? null : options.Knowledge.ExtractionModel)
                        : await chat.CompleteAsync(system ?? System, prompt, ct, 1500);
                }
                catch (HttpRequestException) when (attempt == 0) { }
                catch (HttpRequestException) { failed++; }
                // An Ollama request that runs past the client timeout (a long part on a slow machine) is a failed call, not a
                // reason to abandon the whole document: it is retried once, then counted and skipped like any other failure.
                catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt == 0) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { failed++; }
            }
            if (raw is null) continue;
            var parsed = Parse(raw);
            if (parsed is null) errors++;
            else facts.AddRange(parsed);
        }
        if (calls > 0 && failed == calls) throw new HttpRequestException($"The model failed on all {calls} part(s) of the conversation.");
        return (facts, calls, errors + failed);
    }

    /// <summary>Messages as "[#index role]" blocks, packed into windows; a message longer than a window is split.</summary>
    public static IEnumerable<string> Windows(IReadOnlyList<SourceTurn> turns, int max)
    {
        var sb = new StringBuilder();
        foreach (var t in turns)
        {
            var text = t.Role == Speakers.Assistant && t.Text.Length > AssistantChars ? t.Text[..AssistantChars] : t.Text;
            for (var start = 0; start < Math.Max(1, text.Length); start += max - 100)
            {
                var piece = text.Substring(start, Math.Min(max - 100, text.Length - start));
                var block = $"[#{t.Index} {t.Role}]\n{piece}\n\n";
                if (sb.Length > 0 && sb.Length + block.Length > max) { yield return sb.ToString(); sb.Clear(); }
                sb.Append(block);
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>Reads {"facts":[...]} (or a bare array) leniently; null when the reply is not JSON.</summary>
    public static List<CandidateFact>? Parse(string raw)
    {
        var s = raw.Trim();
        var a = s.IndexOfAny(['{', '[']);
        var b = Math.Max(s.LastIndexOf('}'), s.LastIndexOf(']'));
        if (a < 0 || b <= a) return null;
        try
        {
            using var doc = JsonDocument.Parse(s[a..(b + 1)]);
            var arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("facts", out var f) && f.ValueKind == JsonValueKind.Array ? f : default;
            if (arr.ValueKind != JsonValueKind.Array) return [];
            var list = new List<CandidateFact>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string Str(string name) => e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : v.ToString() : "";
                Dictionary<string, string>? attrs = null;
                if (e.TryGetProperty("attributes", out var at) && at.ValueKind == JsonValueKind.Object)
                    attrs = at.EnumerateObject().Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Value.ValueKind == JsonValueKind.String ? g.First().Value.GetString() ?? "" : g.First().Value.ToString());
                list.Add(new CandidateFact
                {
                    Type = Str("type"), Name = Str("name"), Claim = Str("claim"), Quote = Str("quote"), Speaker = Str("speaker"),
                    Signal = Str("signal"), Project = Str("project"), Attributes = attrs
                });
            }
            return list;
        }
        catch (JsonException) { return null; }
    }
}
