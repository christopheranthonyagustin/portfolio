using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;

namespace Mindora.App;

/// <summary>
/// Mindora's MCP server (stdio, JSON-RPC 2.0, one message per line). The one canonical access to the vault's knowledge
/// for ChatGPT (through the OpenAI tunnel), Claude Desktop/Code and Gemini CLI: each client starts an instance; all of
/// them read the same database and index through the same retrieval engine. Every tool is read-only. Responses are
/// compact and budgeted, with source references. Tool calls are audited (tool, query, size, time), never their results.
/// </summary>
public sealed class McpServer(QueryEngine engine, Store store, MindoraOptions options, RetrievalTools? files = null)
{
    public const string Name = "mindora";
    private static readonly string[] Versions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly JsonSerializerOptions Compact = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public async Task RunAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var gate = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            // Requests are handled concurrently (a slow search does not block a ping); replies are written one at a time.
            running.Add(Task.Run(async () =>
            {
                var reply = await HandleAsync(line, ct);
                if (reply is null) return;
                await gate.WaitAsync(ct);
                try { await writer.WriteLineAsync(reply.ToJsonString()); }
                finally { gate.Release(); }
            }, ct));
            running.RemoveAll(t => t.IsCompleted);
        }
        await Task.WhenAll(running);
    }

    /// <summary>One JSON-RPC message in, the reply out (null for a notification).</summary>
    public async Task<JsonObject?> HandleAsync(string line, CancellationToken ct)
    {
        JsonNode? id = null;
        try
        {
            var msg = JsonNode.Parse(line)?.AsObject() ?? throw new JsonException("not an object");
            id = msg["id"]?.DeepClone();
            var method = msg["method"]?.GetValue<string>() ?? "";
            var p = msg["params"] as JsonObject;
            if (id is null) return null;   // notifications (initialized, cancelled) need no reply
            JsonNode result = method switch
            {
                "initialize" => Initialize(p),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = Tools(files is not null) },
                "tools/call" => await CallAsync(p, ct),
                "resources/list" => new JsonObject { ["resources"] = new JsonArray() },
                "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                _ => throw new MethodNotFound(method)
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (MethodNotFound e) { return Error(id, -32601, "method not found: " + e.Message); }
        catch (JsonException e) { return Error(id, -32700, "parse error: " + e.Message); }
        catch (Exception e) when (e is not OperationCanceledException) { return Error(id, -32603, e.Message); }
    }

    private sealed class MethodNotFound(string m) : Exception(m);

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static JsonObject Initialize(JsonObject? p)
    {
        var asked = p?["protocolVersion"]?.GetValue<string>();
        return new JsonObject
        {
            ["protocolVersion"] = asked is not null && Versions.Contains(asked) ? asked : Versions[0],
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = Name, ["version"] = "1.0.0" },
            ["instructions"] = "Mindora is the owner's local, private knowledge base over their Obsidian vault (C:\\portfolio). " +
                               "Use search for questions, find_files to locate original files (latest CV, a PDF, a spreadsheet), get_file to read one with page/slide/sheet references, " +
                               "list_records to enumerate a folder, related for linked notes, fetch to read one indexed source, get_project_context for a project's checkpoint. " +
                               "Cite the returned paths. If a tool finds nothing, say so: do not answer from memory as if it were retrieved."
        };
    }

    private static JsonArray Tools(bool withFiles)
    {
        var search = new JsonObject
        {
            ["query"] = Prop("string", "The question or keywords."),
            ["include_chats"] = Prop("boolean", "Also search captured AI chat transcripts (default false)."),
            ["max_chars"] = Prop("integer", "Size budget for the excerpts (default 6000, max 20000).")
        };
        if (withFiles)
        {
            search["mode"] = Enum("auto (routed: direct, hybrid or graph), hybrid, lexical (SQLite FTS5/BM25 only) or semantic (Qdrant bge-m3 only). Default auto.", "auto", "hybrid", "lexical", "semantic");
            search["folder"] = Prop("string", "Optional filter: only results under this vault folder (off by default; all knowledge is searched).");
            search["types"] = Arr("Optional filter: file types, for example [\"pdf\",\"docx\"].");
        }
        var list = Core();
        list.Insert(0, Tool("search", "Search the owner's knowledge base (notes and documents). Returns cited excerpts with scores, the retrieval route and source references, within a size budget; chat transcripts are left out unless include_chats is true. Questions about filled-in forms also get an exact answer read from the form's fields.", search, "query"));
        if (!withFiles) return list;
        list.Add(Tool("status", "Health of Mindora: SQLite, Qdrant, Ollama, counts of sources and chunks.", new JsonObject()));
        list.Add(Tool("find_files", "Find original files anywhere in the vault by words in their name or path (cv also matches resume), type and date. Sorted newest first; copies and versions of one document form a family and the newest is marked is_latest. Use for \"my latest CV\", \"the DICT application PDF\", \"the budget spreadsheet\".",
            new JsonObject
            {
                ["query"] = Prop("string", "Words that appear in the file name or folder, for example \"cv\" or \"dict application\"."),
                ["folder"] = Prop("string", "Optional vault folder to search in."),
                ["types"] = Arr("Optional file types, for example [\"pdf\",\"docx\"]."),
                ["modified_after"] = Prop("string", "Optional date (yyyy-mm-dd)."),
                ["modified_before"] = Prop("string", "Optional date (yyyy-mm-dd)."),
                ["latest_only"] = Prop("boolean", "Only the newest file of each family (default false)."),
                ["max_results"] = Prop("integer", "Default 50, max 200.")
            }));
        list.Add(Tool("get_file", "Retrieve one original file by vault path or source:<n>: its identity (name, path, type, size, modified, sha256, index status, duplicate of), its text with page, slide or sheet references (from the index, or extracted now if the index is older), and optionally the file itself (base64, up to 5 MB). exists:false when it is not there.",
            new JsonObject
            {
                ["id"] = Prop("string", "Vault path (relative or C:/portfolio/...) or source:<n>."),
                ["include_text"] = Prop("boolean", "Default true."),
                ["max_chars"] = Prop("integer", "Text budget (default 12000, max 60000)."),
                ["include_content"] = Prop("boolean", "Also return the file bytes as an embedded resource (default false).")
            }, "id"));
        list.Add(Tool("related", "Notes and documents linked to or from a source (wikilinks, Markdown links) and those sharing its tags.",
            new JsonObject { ["id"] = Prop("string", "Vault path or source:<n>."), ["max"] = Prop("integer", "Default 20.") }, "id"));
        list.Add(Tool("verify_answer", "Check a drafted answer against Mindora evidence before giving it: each claim is compared with the source passages (terms, figures, dates, negation) and each citation ([chunk:N] or [n]) is checked. Returns ACCEPT, ACCEPT_WITH_QUALIFICATION, REJECT_AND_REGENERATE or ABSTAIN, per-claim status and the evidence sufficiency. Use the chunk ids from search.",
            new JsonObject
            {
                ["question"] = Prop("string", "The user question."),
                ["answer"] = Prop("string", "The drafted answer, with [chunk:N] citations where possible."),
                ["evidence_ids"] = Arr("Optional chunk ids (chunk:N) the answer is based on; default: a fresh search for the question."),
                ["include_chats"] = Prop("boolean", "When no ids are given, also use chat transcripts (default false).")
            }, "question", "answer"));
        return list;
    }

    private static JsonObject Enum(string description, params string[] values) => new() { ["type"] = "string", ["description"] = description, ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
    private static JsonObject Arr(string description) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = description };

    private static JsonArray Core() =>
    [
        Tool("fetch", "Read one source by the id a search or list_records returned (\"chunk:<n>\", \"source:<n>\") or by its vault path. Text is cut at max_chars; page numbers are kept.",
            new JsonObject
            {
                ["id"] = Prop("string", "chunk:<n>, source:<n>, or a vault-relative path such as Certifications/README.md."),
                ["max_chars"] = Prop("integer", "Size budget (default 8000, max 40000).")
            }, "id"),
        Tool("list_records", "List every file under a vault folder (recursively) as records: path, type, size, date, index status, the first words of its text, and whether it is a duplicate copy of another file. Use it to enumerate (for example all certificates) instead of relying on an index note.",
            new JsonObject
            {
                ["folder"] = Prop("string", "Vault-relative folder, for example Certifications."),
                ["offset"] = Prop("integer", "Skip this many records (paging, default 0)."),
                ["max_chars"] = Prop("integer", "Size budget (default 20000, max 60000).")
            }, "folder"),
        Tool("get_project_context", "The compact checkpoint of a project: the Checkpoint section of its PROJECT_STATE.md (status, decisions, next tasks) plus its CLAUDE.md working rules, within a size budget; other state sections are listed by heading and returned one at a time with section. Start a development session from this instead of a long conversation.",
            new JsonObject
            {
                ["project"] = Prop("string", "Project folder under Projects/, for example Mindora."),
                ["section"] = Prop("string", "Optional: words from one heading in other_sections, to read only that section."),
                ["max_chars"] = Prop("integer", "Size budget (default 8000, max 40000).")
            }, "project"),
    ];

    private static JsonObject Tool(string name, string description, JsonObject props, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()) },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false }
    };

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private async Task<JsonObject> CallAsync(JsonObject? p, CancellationToken ct)
    {
        var name = p?["name"]?.GetValue<string>() ?? "";
        var a = p?["arguments"] as JsonObject ?? [];
        var sw = Stopwatch.StartNew();
        string text;
        RetrievalTools.FileResult? file = null;
        var isError = false;
        try
        {
            if (files is null && name is not ("search" or "fetch" or "list_records" or "get_project_context")) throw new ArgumentException("unknown tool: " + name);
            text = name switch
            {
                "search" => await SearchAsync(Str(a, "query"), a["include_chats"]?.GetValue<bool>() ?? false, Int(a, "max_chars", 6000, 20000), ct,
                    a["mode"]?.ToString(), a["folder"]?.ToString(), Strs(a, "types")),
                "status" => await files!.StatusAsync(ct),
                "find_files" => files!.FindFilesJson(a["query"]?.ToString(), a["folder"]?.ToString(), Strs(a, "types"), Date(a, "modified_after"), Date(a, "modified_before"),
                    a["latest_only"]?.GetValue<bool>() ?? false, Int(a, "max_results", 50, 200), ct),
                "get_file" => (file = await files!.GetFileAsync(Str(a, "id"), a["include_text"]?.GetValue<bool>() ?? true, Int(a, "max_chars", 12000, 60000), a["include_content"]?.GetValue<bool>() ?? false, ct)).Json,
                "related" => files!.Related(Str(a, "id"), Int(a, "max", 20, 100)),
                "verify_answer" => await VerifyAnswerAsync(Str(a, "question"), Str(a, "answer"), Strs(a, "evidence_ids"), a["include_chats"]?.GetValue<bool>() ?? false, ct),
                // Compatibility with the generic filesystem server's tool names (clients that cached its tool list): same
                // vault limit, read-only, answered by Mindora's own services.
                "list_allowed_directories" => "Allowed directories:\n" + files!.VaultRoot,
                "read_text_file" or "read_file" => await files!.ReadTextAsync(Str(a, "path"), IntOrNull(a, "head"), IntOrNull(a, "tail"), ct),
                "read_multiple_files" => await ReadManyAsync(a, ct),
                "list_directory" => files!.ListDirectory(Str(a, "path")),
                "directory_tree" => files!.DirectoryTree(Str(a, "path")),
                "search_files" => files!.SearchFilesGlob(Str(a, "path"), Str(a, "pattern"), ct),
                "get_file_info" => (await files!.GetFileAsync(Str(a, "path"), false, 0, false, ct)).Json,
                "fetch" => Fetch(Str(a, "id"), Int(a, "max_chars", 8000, 40000)),
                "list_records" => ListRecords(Str(a, "folder"), Int(a, "offset", 0, int.MaxValue), Int(a, "max_chars", 20000, 60000)),
                "get_project_context" => ProjectContext(Str(a, "project"), a["section"]?.ToString(), Int(a, "max_chars", 8000, 40000)),
                _ => throw new ArgumentException("unknown tool: " + name)
            };
        }
        catch (ArgumentException e) { text = e.Message; isError = true; }
        store.Audit("mcp.call", name, new { query = a["query"]?.ToString() ?? a["id"]?.ToString() ?? a["path"]?.ToString() ?? a["folder"]?.ToString() ?? a["project"]?.ToString(), chars = text.Length, ms = sw.ElapsedMilliseconds, error = isError });
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        if (file is { Base64: { } b64 })
            content.Add(new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = file.Uri, ["mimeType"] = file.MimeType, ["blob"] = b64 } });
        return new JsonObject { ["content"] = content, ["isError"] = isError };
    }

    private static List<string>? Strs(JsonObject a, string key) => a[key] switch
    {
        JsonArray arr => arr.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToList(),
        JsonValue v when v.ToString() is { Length: > 0 } s => s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).ToList(),
        _ => null
    };

    private static int? IntOrNull(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static DateTime? Date(JsonObject a, string key) =>
        a[key]?.ToString() is { Length: > 0 } s ? (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : throw new ArgumentException($"'{key}' must be a date (yyyy-mm-dd)")) : null;

    private async Task<string> ReadManyAsync(JsonObject a, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var p in Strs(a, "paths") ?? throw new ArgumentException("'paths' is required"))
        {
            try { sb.Append(p).Append(":\n").Append(await files!.ReadTextAsync(p, null, null, ct)); }
            catch (ArgumentException e) { sb.Append(p).Append(": Error - ").Append(e.Message); }
            sb.Append("\n---\n");
            if (sb.Length > 60_000) { sb.Append("(stopped at 60000 characters)"); break; }
        }
        return sb.ToString();
    }

    private static string Str(JsonObject a, string key) => a[key]?.ToString() is { Length: > 0 } s ? s : throw new ArgumentException($"'{key}' is required");
    private static int Int(JsonObject a, string key, int dflt, int max) => Math.Clamp(a[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : dflt, 0, max);

    private static bool IsChat(RetrievedChunk c) => c.Kind == SourceKind.ConversationTurn || c.SourceUri.StartsWith("conv:", StringComparison.Ordinal);

    public async Task<string> SearchAsync(string query, bool includeChats, int maxChars, CancellationToken ct, string? mode = null, string? folder = null, IReadOnlyCollection<string>? types = null)
    {
        var filter = files?.Filter(folder, types);
        // Fix 1: chats and filters are excluded before candidate selection (not after ranking).
        var request = new RetrievalRequest(ExcludeChats: !includeChats, Exclude: filter);
        RetrievalDiagnostics? diag = null;
        mode = (mode ?? "auto").ToLowerInvariant();
        IReadOnlyList<RetrievedChunk> context;
        (string Text, List<string> Flags)? form = null;
        string route;
        if (mode is "lexical" or "semantic")
        {
            if (files is null) throw new ArgumentException("mode " + mode + " is not available");
            (var hits, diag) = await files.SearchModeAsync(query, mode == "lexical" ? Mindora.Infrastructure.Retrieval.RetrievalMode.Lexical : Mindora.Infrastructure.Retrieval.RetrievalMode.Dense, 8, request, ct);
            var used = 0;
            context = Mindora.Core.Security.UntrustedContent.CleanAll(hits).TakeWhile(h => (used += h.Text.Length) <= maxChars || used == h.Text.Length).ToList();
            route = mode == "lexical" ? "lexical (SQLite FTS5/BM25)" : "semantic (Qdrant, bge-m3)";
        }
        else if (mode is "auto" or "hybrid")
        {
            var r = await engine.RetrieveDetailedAsync(query, maxChars, request, ct, forceHybrid: mode == "hybrid");
            context = r.Context; form = r.Form; diag = r.Diagnostics;
            route = r.Trace.FirstOrDefault(l => l.StartsWith("route:", StringComparison.Ordinal))?[6..].Trim() ?? "hybrid";
            if (diag.Route is { } dr && dr.StartsWith("RuntimeStatus", StringComparison.Ordinal)) route = dr;
        }
        else throw new ArgumentException("mode must be auto, hybrid, lexical or semantic");
        var results = context.Select(c => new
        {
            score = c.Score == 0 ? (double?)null : Math.Round(c.Score, 4),
            lexical_score = c.LexicalScore is { } ls ? Math.Round(ls, 4) : (double?)null,
            semantic_score = c.DenseScore is { } ds ? Math.Round(ds, 4) : (double?)null,
            retriever = c.Retriever.Length == 0 ? null : c.Retriever,
            id = c.ChunkId > 0 ? "chunk:" + c.ChunkId : c.SourceUri,
            source = c.ChunkId > 0 ? "source:" + c.SourceId : c.SourceUri,
            title = c.Title,
            path = PathOf(c.SourceUri),
            url = engine.NoteLink(c.SourceUri),
            page = c.Page,
            section = c.Section,
            status = c.Status.ToString(),
            also_in = c.AlsoIn,
            text = c.Text
        }).ToList();
        if (diag is not null) diag.FinalResults = results.Count;
        var evidence = Mindora.Core.Evidence.EvidenceAssessor.Assess(query, context, SourceInfo(context), rarity: Rarity(query, includeChats));
        return JsonSerializer.Serialize(new
        {
            query, mode, route, filters = folder is null && types is null ? null : new { folder, types },
            form_answer = form?.Text, flagged = form is { Flags.Count: > 0 } f ? f.Flags : null,
            results,
            evidence = new { sufficiency = evidence.Sufficiency.ToString(), evidence.Coverage, evidence.Missing, evidence.Conflicts, possible_conflicts = evidence.PossibleConflicts, evidence.Reasons,
                items = evidence.Items.Select(i => new { id = "chunk:" + i.ChunkId, i.Authority, i.Classification, i.Freshness, i.Quality, i.SourceModified, i.Ingested, i.Version, i.Notes }) },
            diagnostics = diag is null ? null : new
            {
                diag.Query, normalized_query = diag.NormalizedQuery, identifiers = diag.Identifiers, route = diag.Route, route_reason = diag.RouteReason, strategy = diag.Strategy,
                execution = diag.Execution, outcome = diag.Outcome, fts_query = diag.FtsQuery,
                lexical_candidates = diag.LexicalCandidates, dense_candidates = diag.DenseCandidates, excluded_chat_candidates = diag.ExcludedChatCandidates,
                excluded_by_filter = diag.ExcludedByFilter, term_document_frequency = diag.TermDocumentFrequency, candidates_after_filtering = diag.CandidatesAfterFiltering, fused_candidates = diag.FusedCandidates,
                reranked_candidates = diag.RerankedCandidates, rejected_low_relevance = diag.RejectedLowRelevance, duplicates_collapsed = diag.DuplicatesCollapsed,
                below_evidence_threshold = diag.BelowEvidenceThreshold, final_results = diag.FinalResults, dense_executed = diag.DenseExecuted, dense_error = diag.DenseError,
                keyword_only_fallback = diag.KeywordOnlyFallback, fusion = diag.Fusion, reranker = diag.Reranker, latency_ms = diag.LatencyMs, warnings = diag.Warnings
            },
            note = results.Count == 0
                ? (diag is { ExcludedChatCandidates: > 0 } ? $"nothing found outside chat transcripts ({diag.ExcludedChatCandidates} chat passage(s) matched; set include_chats=true to see them); do not substitute memory"
                   : "nothing found in Mindora for this query; do not substitute memory")
                : null
        }, Compact);
    }

    private Dictionary<long, Mindora.Core.Evidence.SourceInfo> SourceInfo(IEnumerable<RetrievedChunk> chunks) =>
        store.SourceTimes(chunks.Select(c => c.SourceId)).ToDictionary(kv => kv.Key, kv => new Mindora.Core.Evidence.SourceInfo(kv.Value.Modified, kv.Value.Ingested, kv.Value.Version));

    /// <summary>Checks a drafted answer against Mindora evidence: the given chunk ids, or a fresh retrieval for the question.</summary>
    private TermRarity? Rarity(string query, bool includeChats)
    {
        if (!options.Retrieval.TermRarityWeighting) return null;
        try { return store.TermRarity(QueryNormalizer.Normalize(query).Terms, !includeChats); } catch (Exception) { return null; }
    }

    public async Task<string> VerifyAnswerAsync(string question, string answer, IReadOnlyCollection<string>? evidenceIds, bool includeChats, CancellationToken ct)
    {
        IReadOnlyList<RetrievedChunk> evidence;
        List<string> missingIds = [];
        if (evidenceIds is { Count: > 0 })
        {
            // runtime:health is the live health reading a search returned for a live operational question (remediation 2026-12-14).
            var live = evidenceIds.Any(i => i == Mindora.Core.Retrieval.RuntimeStatus.SourceUri) && engine.LiveStatus is { } ls ? await ls(ct) : null;
            var ids = evidenceIds.Where(i => i != Mindora.Core.Retrieval.RuntimeStatus.SourceUri)
                .Select(i => i.StartsWith("chunk:", StringComparison.Ordinal) && long.TryParse(i[6..], out var x) ? x : throw new ArgumentException("evidence_ids must be chunk ids (chunk:N) or runtime:health: " + i)).ToList();
            var found = store.GetChunks(ids).ToDictionary(c => c.ChunkId);
            evidence = ids.Where(found.ContainsKey).Select(i => Mindora.Core.Security.UntrustedContent.Clean(found[i])).ToList();
            if (live is not null) evidence = [live, .. evidence];
            // An id that names no indexed passage is reported, not silently dropped (remediation 2026-12-14, P4).
            missingIds = ids.Where(i => !found.ContainsKey(i)).Select(i => "chunk:" + i).ToList();
        }
        else
        {
            // Evidence for the question and for the draft's own wording: a claim is checked against the passages that state it,
            // which a search for the question alone may rank below the budget (benchmark 2026-12-13, receiver port).
            var request = new RetrievalRequest(ExcludeChats: !includeChats);
            var byQuestion = (await engine.RetrieveDetailedAsync(question, 12000, request, ct)).Context;
            var byAnswer = (await engine.RetrieveDetailedAsync(answer.Length > 600 ? answer[..600] : answer, 8000, request, ct)).Context;
            evidence = byQuestion.Concat(byAnswer).GroupBy(c => c.ChunkId).Select(g => g.First()).ToList();
        }
        var audit = Mindora.Core.Evidence.ClaimVerifier.Verify(question, answer, evidence, SourceInfo(evidence), Rarity(question, includeChats));
        return JsonSerializer.Serialize(new
        {
            outcome = audit.Outcome.ToString(), audit.Issues, material_claims = audit.Material, supported_claims = audit.SupportedCount,
            unknown_evidence_ids = missingIds.Count > 0 ? missingIds : null,
            cited = audit.Claims.SelectMany(c => c.Citations).Distinct().ToList(),
            claims = audit.Claims.Select(c => new { c.Id, c.Text, c.Type, status = c.Status.ToString(), evidence = c.EvidenceChunkId is { } e ? "chunk:" + e : null, quote = c.EvidenceQuote, c.Overlap, c.Citations, c.Issues }),
            evidence = new { sufficiency = audit.Evidence.Sufficiency.ToString(), audit.Evidence.Coverage, audit.Evidence.Missing, audit.Evidence.Conflicts, possible_conflicts = audit.Evidence.PossibleConflicts, audit.Evidence.Reasons,
                items = audit.Evidence.Items.Select(i => new { id = "chunk:" + i.ChunkId, source = "source:" + i.SourceId, path = PathOf(i.SourceUri), i.Title, i.Location, i.SourceType, i.Status, i.Authority, i.Classification, i.Freshness, i.Relevance, i.Quality, i.SourceModified, i.Ingested, i.Version, i.Retriever, i.Notes }) },
            note = "Deterministic check (terms, figures, dates, negation, citations). It flags what the evidence does not state; it does not prove truth."
        }, Compact);
    }

    public string Fetch(string id, int maxChars)
    {
        if (id.StartsWith("chunk:", StringComparison.Ordinal) && long.TryParse(id[6..], out var cid))
        {
            var ch = store.GetChunkRow(cid) ?? throw new ArgumentException("no such chunk: " + id);
            var src = store.GetSource(ch.SourceId);
            return JsonSerializer.Serialize(new { id, source = "source:" + ch.SourceId, title = src?.Title, path = src is null ? null : PathOf(src.Uri), page = ch.Page, section = ch.Section, text = Cut(Mindora.Core.Security.UntrustedContent.Clean(ch.Text).Text, maxChars) }, Compact);
        }
        var s = id.StartsWith("source:", StringComparison.Ordinal) && long.TryParse(id[7..], out var sid) ? store.GetSource(sid)
            : store.GetSourceByIdentity("file:" + Rel(id).ToLowerInvariant());
        if (s is null) throw new ArgumentException("not in the index: " + id + " (use list_records to see a folder's files)");
        if (s.LinkedToSourceId is { } original && store.GetSource(original) is { } o) s = o;   // a copy: read the original's text
        var sb = new StringBuilder();
        foreach (var c in store.ChunksForSource(s.Id))
        {
            if (sb.Length >= maxChars) break;
            if (c.Page is { } pg) sb.Append("[p.").Append(pg).Append("] ");
            sb.Append(Mindora.Core.Security.UntrustedContent.Clean(c.Text).Text).Append("\n\n");
        }
        var full = sb.ToString().TrimEnd();
        return JsonSerializer.Serialize(new { id = "source:" + s.Id, title = s.Title, path = PathOf(s.Uri), status = s.Status.ToString(), evidence = s.EvidenceStatus.ToString(), truncated = full.Length > maxChars ? true : (bool?)null, text = Cut(full, maxChars) }, Compact);
    }

    public string ListRecords(string folder, int offset, int maxChars)
    {
        var root = Path.GetFullPath(options.VaultPath);
        var dir = Path.GetFullPath(Path.Combine(root, Rel(folder)));
        if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("the folder must be inside the vault");
        if (!Directory.Exists(dir)) throw new ArgumentException("no such folder in the vault: " + folder);
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part.StartsWith('.') || part is "node_modules" or "bin" or "obj"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var records = new List<object>();
        var used = 0;
        var next = (int?)null;
        for (var i = offset; i < files.Count; i++)
        {
            var rel = Path.GetRelativePath(root, files[i]).Replace('\\', '/');
            var src = store.GetSourceByIdentity("file:" + rel.ToLowerInvariant());
            var copyOf = src?.LinkedToSourceId is { } l ? store.GetSource(l) : null;
            var first = src is null ? null : store.ChunksForSource(copyOf?.Id ?? src.Id).FirstOrDefault()?.Text is { } t0 ? Mindora.Core.Security.UntrustedContent.Clean(t0).Text : null;
            var info = new FileInfo(files[i]);
            var r = new
            {
                path = rel,
                type = info.Extension.TrimStart('.').ToLowerInvariant(),
                kb = (int)Math.Ceiling(info.Length / 1024.0),
                modified = info.LastWriteTime.ToString("yyyy-MM-dd"),
                indexed = src is null ? "no" : src.Status.ToString(),
                id = src is null ? null : "source:" + src.Id,
                duplicate_of = copyOf is null ? null : PathOf(copyOf.Uri),
                archived = rel.Contains("archive", StringComparison.OrdinalIgnoreCase) || rel.Contains("/old/", StringComparison.OrdinalIgnoreCase) ? true : (bool?)null,
                starts = first is null ? null : Cut(string.Join(' ', first.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 160)
            };
            var size = JsonSerializer.Serialize(r, Compact).Length;
            if (used + size > maxChars && records.Count > 0) { next = i; break; }
            records.Add(r);
            used += size;
        }
        return JsonSerializer.Serialize(new { folder = Path.GetRelativePath(root, dir).Replace('\\', '/'), total = files.Count, offset, returned = records.Count, next_offset = next, records }, Compact);
    }

    /// <summary>
    /// A project's checkpoint within a budget: CLAUDE.md (working rules) in full, then PROJECT_STATE.md (the one state and
    /// handoff note): its "## Checkpoint" section in full and the other sections as an outline, unless one is asked for.
    /// </summary>
    public string ProjectContext(string project, string? section, int maxChars)
    {
        var root = Path.GetFullPath(options.VaultPath);
        var dir = Path.GetFullPath(Path.Combine(root, "Projects", Rel(project)));
        if (!dir.StartsWith(Path.Combine(root, "Projects") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir)) throw new ArgumentException("no such project under Projects/: " + project);
        var parts = new List<object>();
        var left = maxChars;
        string RelOf(string f) => Path.GetRelativePath(root, f).Replace('\\', '/');
        var state = new[] { "PROJECT_STATE.md", "SESSION-HANDOFF.md" }.Select(n => Path.Combine(dir, n)).FirstOrDefault(File.Exists);
        if (state is not null)
        {
            var sections = SplitSections(File.ReadAllText(state));
            var wanted = section is { Length: > 0 }
                ? sections.Where(s => s.Heading.Contains(section, StringComparison.OrdinalIgnoreCase)).ToList()
                : sections.Where(s => s.Heading.Length == 0 || s.Heading.StartsWith("Checkpoint", StringComparison.OrdinalIgnoreCase)).ToList();
            if (section is { Length: > 0 } && wanted.Count == 0) throw new ArgumentException($"no section matching '{section}' in {RelOf(state)}");
            var text = Cut(string.Join("\n\n", wanted.Select(s => s.Text)).Trim(), Math.Max(500, left));
            left -= text.Length;
            parts.Add(new
            {
                path = RelOf(state),
                modified = File.GetLastWriteTime(state).ToString("yyyy-MM-dd HH:mm"),
                text,
                other_sections = sections.Where(s => s.Heading.Length > 0 && !wanted.Contains(s)).Select(s => s.Heading).ToList()
            });
        }
        var rules = Path.Combine(dir, "CLAUDE.md");
        if (File.Exists(rules) && section is not { Length: > 0 })
        {
            var text = Cut(File.ReadAllText(rules), Math.Max(500, left));
            parts.Add(new { path = RelOf(rules), modified = File.GetLastWriteTime(rules).ToString("yyyy-MM-dd HH:mm"), text });
        }
        if (parts.Count == 0) throw new ArgumentException("no checkpoint (PROJECT_STATE.md or CLAUDE.md) in Projects/" + project);
        return JsonSerializer.Serialize(new { project, files = parts, hint = state is null ? null : "pass section=<heading words> for one of other_sections" }, Compact);
    }

    /// <summary>Splits markdown at "## " headings; the text before the first one has an empty heading.</summary>
    public static List<(string Heading, string Text)> SplitSections(string markdown)
    {
        var list = new List<(string, string)>();
        var heading = "";
        var sb = new StringBuilder();
        foreach (var line in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (sb.ToString().Trim().Length > 0) list.Add((heading, sb.ToString().Trim()));
                heading = line[3..].Trim();
                sb.Clear();
            }
            sb.Append(line).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) list.Add((heading, sb.ToString().Trim()));
        return list;
    }

    private static string Rel(string path) => path.Replace('\\', '/').Trim().TrimStart('/');
    private static string PathOf(string uri) => uri.StartsWith("file:", StringComparison.Ordinal) ? uri[5..] : uri;
    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max] + " …";
}
