using Mindora.Core.Retrieval;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.App;

/// <summary>
/// The file and metadata side of Mindora's MCP server: finding original files across the vault, reading one (identity,
/// extracted text with page/slide/sheet references, optionally its bytes), its link neighbourhood, lexical-only and
/// semantic-only search, and health. Everything is read-only, limited to the vault and size-budgeted; nothing here
/// re-implements retrieval: it reads the registry (SQLite), the existing extractors and the existing retriever.
/// </summary>
public sealed partial class RetrievalTools(Store store, MindoraOptions options, ExtractorRegistry extractors, HybridRetriever retriever, HealthService health)
{
    private static readonly JsonSerializerOptions Compact = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    public const long MaxContentBytes = 5L * 1024 * 1024;

    // ---------- paths ----------

    public string VaultRoot => Path.GetFullPath(options.VaultPath).TrimEnd(Path.DirectorySeparatorChar);

    /// <summary>A vault-relative or absolute path (forward or back slashes, "file:" prefix allowed) to a full path inside the vault.</summary>
    public string Resolve(string path)
    {
        var p = path.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (p.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) p = p[5..].TrimStart(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(VaultRoot, p.TrimStart(Path.DirectorySeparatorChar)));
        if (!full.Equals(VaultRoot, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(VaultRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("the path must be inside the vault (" + VaultRoot + ")");
        return full;
    }

    public string Relative(string full) => Path.GetRelativePath(VaultRoot, full).Replace('\\', '/');

    private static bool Skipped(string relative) =>
        relative.Split('/').Any(part => part.StartsWith('.') || part is "node_modules" or "bin" or "obj" or "packages");

    private SourceRow? SourceFor(string full) => store.GetSourceByIdentity("file:" + Relative(full).ToLowerInvariant());

    // ---------- status ----------

    public async Task<string> StatusAsync(CancellationToken ct)
    {
        var h = await health.CheckAsync(ct);
        return JsonSerializer.Serialize(new { healthy = h.Healthy, degraded = h.Degraded, vault = VaultRoot, checks = h.Checks, counts = store.Stats() }, Compact);
    }

    // ---------- find_files ----------

    private static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cv"] = ["cv", "resume", "résumé", "curriculum vitae", "curriculum"],
        ["resume"] = ["cv", "resume", "résumé", "curriculum vitae", "curriculum"],
        ["spreadsheet"] = [".xlsx", ".xlsm", ".csv"],
        ["slides"] = [".pptx"],
        ["presentation"] = [".pptx"],
    };

    public sealed record FileHit(string Path, string Name, string Type, long Bytes, DateTime Modified, string? Id, string Indexed, string? DuplicateOf, string Family);

    /// <summary>
    /// Files whose vault path contains every word of <paramref name="query"/> (a word also matches its synonyms, e.g. cv/resume),
    /// optionally limited to a folder, file types and a modification window. Copies and versions of the same document are
    /// grouped into a family (name without dates, version and copy markers); the newest of each family is marked latest.
    /// </summary>
    public List<FileHit> FindFiles(string? query, string? folder, IReadOnlyCollection<string>? types, DateTime? after, DateTime? before, CancellationToken ct, int cap = 200_000)
    {
        var root = folder is { Length: > 0 } ? Resolve(folder) : VaultRoot;
        if (!Directory.Exists(root)) throw new ArgumentException("no such folder in the vault: " + folder);
        var words = (query ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1 && !StopWords.Contains(w)).ToList();
        var exts = types?.Select(t => t.StartsWith('.') ? t.ToLowerInvariant() : "." + t.ToLowerInvariant()).ToHashSet();
        var hits = new List<FileHit>();
        var seen = 0;
        var pending = new Stack<string>([root]);
        while (pending.Count > 0 && seen < cap)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            IEnumerable<string> subdirs = [], files = [];
            try { subdirs = Directory.EnumerateDirectories(dir); files = Directory.EnumerateFiles(dir); } catch (UnauthorizedAccessException) { continue; } catch (IOException) { continue; }
            foreach (var d in subdirs) if (!Skipped(Relative(d))) pending.Push(d);
            foreach (var f in files)
            {
                if (++seen > cap) break;
                var rel = Relative(f);
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (exts is not null && !exts.Contains(ext)) continue;
                var hay = rel.ToLowerInvariant();
                if (!words.All(w => Synonyms.TryGetValue(w, out var alts) ? alts.Any(a => hay.Contains(a) || ext == a) : hay.Contains(w))) continue;
                var fi = new FileInfo(f);
                if (after is { } a2 && fi.LastWriteTime < a2) continue;
                if (before is { } b && fi.LastWriteTime > b) continue;
                var src = SourceFor(f);
                var dup = src?.LinkedToSourceId is { } l ? store.GetSource(l)?.Path : null;
                hits.Add(new FileHit(rel, fi.Name, ext.TrimStart('.'), fi.Length, fi.LastWriteTime, src is null ? null : "source:" + src.Id,
                    src is null ? "no" : src.Status.ToString(), dup, Family(fi.Name)));
            }
        }
        return hits.OrderByDescending(h => h.Modified).ToList();
    }

    private static readonly HashSet<string> StopWords = ["my", "the", "a", "an", "of", "for", "and", "file", "files", "document", "documents", "latest", "newest", "find", "retrieve", "get", "show"];

    /// <summary>"CV_Jane Doe 2025 v3 (1).pdf" and "cv-jane-doe-final.docx" are one family: "cv jane doe".</summary>
    public static string Family(string fileName)
    {
        var s = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        s = FamilyNoise().Replace(s, " ");
        return string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    [GeneratedRegex(@"\(\d+\)|\b(v|ver|version|rev)\s*\d+(\.\d+)*\b|\b(final|draft|copy|updated|new|old|latest)\b|\b(19|20)\d{2}([-_. ]?\d{1,2}){0,2}\b|\b\d{1,2}[-_. ]\d{1,2}[-_. ](19|20)?\d{2}\b|[_\-.]+")]
    private static partial Regex FamilyNoise();

    public string FindFilesJson(string? query, string? folder, IReadOnlyCollection<string>? types, DateTime? after, DateTime? before, bool latestOnly, int maxResults, CancellationToken ct)
    {
        var hits = FindFiles(query, folder, types, after, before, ct);
        var latestOfFamily = hits.GroupBy(h => h.Family).ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.Modified).First().Path);
        var shown = (latestOnly ? hits.Where(h => latestOfFamily[h.Family] == h.Path) : hits).Take(Math.Clamp(maxResults, 1, 200)).ToList();
        return JsonSerializer.Serialize(new
        {
            query, folder, total = hits.Count, returned = shown.Count,
            latest = hits.FirstOrDefault()?.Path,
            note = hits.Count == 0 ? "no file in the vault matches; nothing was guessed" : "sorted newest first; 'is_latest' marks the newest file of each family (copies and versions of one document)",
            files = shown.Select(h => new
            {
                path = h.Path, name = h.Name, type = h.Type, kb = (int)Math.Ceiling(h.Bytes / 1024.0), modified = h.Modified.ToString("yyyy-MM-dd HH:mm"),
                id = h.Id, indexed = h.Indexed, duplicate_of = h.DuplicateOf, family = h.Family, is_latest = latestOfFamily[h.Family] == h.Path
            })
        }, Compact);
    }

    // ---------- get_file ----------

    public sealed record FileResult(string Json, string? Base64, string? MimeType, string? Uri);

    public async Task<FileResult> GetFileAsync(string id, bool includeText, int maxChars, bool includeContent, CancellationToken ct)
    {
        string full;
        SourceRow? src = null;
        if (id.StartsWith("source:", StringComparison.Ordinal) && long.TryParse(id[7..], out var sid))
        {
            src = store.GetSource(sid) ?? throw new ArgumentException("not in the index: " + id);
            if (src.Path is null) throw new ArgumentException($"{id} is not a file (it is a {src.Kind}); use fetch");
            full = Resolve(src.Path);
        }
        else full = Resolve(id);
        if (!File.Exists(full))
            return new(JsonSerializer.Serialize(new { requested = id, path = Relative(full), exists = false, status = "not_found", note = "the file does not exist in the vault; nothing was retrieved or guessed" }, Compact), null, null, null);
        src ??= SourceFor(full);
        var fi = new FileInfo(full);
        string sha;
        await using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        string? text = null, textSource = null, textStatus = null;
        bool? truncated = null;
        if (includeText)
        {
            var indexedCurrent = src is not null && src.ContentHash.Equals(sha, StringComparison.OrdinalIgnoreCase);
            var parts = new List<(string Ref, string Text)>();
            if (src is not null && (indexedCurrent || src.LinkedToSourceId is not null))
            {
                var read = src.LinkedToSourceId is { } orig && store.GetSource(orig) is { } o ? o : src;
                parts.AddRange(store.ChunksForSource(read.Id).Select(c => (Ref(c.Page, c.Sheet, c.Section, fi.Extension), Mindora.Core.Security.UntrustedContent.Clean(c.Text).Text)));
                textSource = "index"; textStatus = indexedCurrent ? "current" : "copy of " + read.Path;
            }
            if (parts.Count == 0 && extractors.For(full) is { } ex)
            {
                var r = await ex.ExtractAsync(full, ct);
                if (r.Success) { parts.AddRange(r.Segments.Select(s => (Ref(s.Page, s.Sheet, s.Section, fi.Extension), s.Text))); textSource = "extracted now (" + r.Extractor + ")"; textStatus = src is null ? "not indexed" : "index is older than the file"; }
                else textStatus = "extraction failed: " + r.Error;
            }
            else if (parts.Count == 0) textStatus = "no text extractor for " + fi.Extension;
            if (parts.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var (r, t) in parts)
                {
                    if (sb.Length >= maxChars) { truncated = true; break; }
                    if (r.Length > 0) sb.Append('[').Append(r).Append("] ");
                    sb.Append(t.Trim()).Append("\n\n");
                }
                text = sb.Length > maxChars ? sb.ToString(0, maxChars) + " …" : sb.ToString().TrimEnd();
                if (sb.Length > maxChars) truncated = true;
            }
        }
        string? b64 = null, contentNote = null;
        if (includeContent)
        {
            if (fi.Length <= MaxContentBytes) b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(full, ct));
            else contentNote = $"file is {fi.Length / 1024} KB; content is returned only up to {MaxContentBytes / 1024} KB. Use the path.";
        }
        var json = JsonSerializer.Serialize(new
        {
            exists = true, status = "retrieved",
            name = fi.Name, path = Relative(full), full_path = full, type = fi.Extension.TrimStart('.').ToLowerInvariant(),
            bytes = fi.Length, modified = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), sha256 = sha,
            id = src is null ? null : "source:" + src.Id, indexed = src?.Status.ToString() ?? "no",
            duplicate_of = src?.LinkedToSourceId is { } d ? store.GetSource(d)?.Path : null,
            evidence = src?.EvidenceStatus.ToString(),
            text_source = textSource, text_status = textStatus, truncated, text,
            content = includeContent ? (b64 is null ? contentNote : "attached as an embedded resource (base64)") : null
        }, Compact);
        return new(json, b64, MimeOf(fi.Extension), new Uri(full).AbsoluteUri);
    }

    private static string Ref(int? page, string? sheet, string? section, string ext) =>
        sheet is { Length: > 0 } ? "sheet " + sheet
        : page is { } p ? (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ? "slide " : "p.") + p
        : section is { Length: > 0 } ? section : "";

    private static string MimeOf(string ext) => ext.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".md" or ".markdown" => "text/markdown",
        ".txt" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream"
    };

    /// <summary>A text file's original content (for the file-server compatibility names); other types return their extracted text.</summary>
    public async Task<string> ReadTextAsync(string path, int? head, int? tail, CancellationToken ct)
    {
        var full = Resolve(path);
        if (!File.Exists(full)) throw new ArgumentException("file not found in the vault: " + Relative(full));
        string text;
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is ".md" or ".markdown" or ".txt" or ".csv" or ".tsv" or ".json" or ".yaml" or ".yml" or ".xml" or ".log" or ".rst")
        {
            if (new FileInfo(full).Length > options.Vault.MaxNoteBytes) throw new ArgumentException("file too large to return as text; use get_file with max_chars");
            text = await File.ReadAllTextAsync(full, ct);
        }
        else
        {
            var r = await GetFileAsync(full, true, 40_000, false, ct);
            text = JsonDocument.Parse(r.Json).RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            if (text.Length == 0) throw new ArgumentException("no text could be read from " + Relative(full));
        }
        if (head is > 0 || tail is > 0)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            text = string.Join('\n', head is > 0 ? lines.Take(head.Value) : lines.TakeLast(tail!.Value));
        }
        return text;
    }

    // ---------- related ----------

    public string Related(string id, int max)
    {
        SourceRow src;
        if (id.StartsWith("source:", StringComparison.Ordinal) && long.TryParse(id[7..], out var sid)) src = store.GetSource(sid) ?? throw new ArgumentException("not in the index: " + id);
        else src = SourceFor(Resolve(id)) ?? throw new ArgumentException("not in the index: " + id);
        using var c = store.Db.Open();
        var outgoing = Db.Query(c, "SELECT DISTINCT l.target_source_id, l.kind FROM links l WHERE l.from_source_id=$s AND l.target_source_id IS NOT NULL", r => (Id: r.GetInt64(0), Kind: r.GetString(1)), ("$s", src.Id));
        var incoming = Db.Query(c, "SELECT DISTINCT l.from_source_id, l.kind FROM links l WHERE l.target_source_id=$s", r => (Id: r.GetInt64(0), Kind: r.GetString(1)), ("$s", src.Id));
        var unresolved = Db.Query(c, "SELECT DISTINCT target FROM links WHERE from_source_id=$s AND target_source_id IS NULL LIMIT 20", r => r.GetString(0), ("$s", src.Id));
        var tags = Db.Query(c, "SELECT tag FROM tags WHERE source_id=$s", r => r.GetString(0), ("$s", src.Id));
        var sameTag = Db.Query(c, "SELECT t2.source_id, COUNT(*) n FROM tags t1 JOIN tags t2 ON t2.tag=t1.tag AND t2.source_id<>t1.source_id WHERE t1.source_id=$s GROUP BY t2.source_id ORDER BY n DESC LIMIT $m",
            r => (Id: r.GetInt64(0), Shared: r.GetInt32(1)), ("$s", src.Id), ("$m", max));
        object Item(long sourceId, string relation) => store.GetSource(sourceId) is { } s
            ? new { id = "source:" + s.Id, title = s.Title, path = s.Path ?? s.Uri, relation }
            : new { id = "source:" + sourceId, title = "(removed)", path = "", relation };
        var items = outgoing.Select(o => Item(o.Id, "links to (" + o.Kind + ")"))
            .Concat(incoming.Select(i => Item(i.Id, "linked from (" + i.Kind + ")")))
            .Concat(sameTag.Select(t => Item(t.Id, $"shares {t.Shared} tag(s)")))
            .Take(Math.Clamp(max, 1, 100) * 3).ToList();
        return JsonSerializer.Serialize(new { id = "source:" + src.Id, title = src.Title, path = src.Path ?? src.Uri, tags, related = items, unresolved_links = unresolved.Count == 0 ? null : unresolved }, Compact);
    }

    // ---------- lexical / semantic ----------

    public async Task<(List<RetrievedChunk> Hits, RetrievalDiagnostics Diagnostics)> SearchModeAsync(string query, RetrievalMode mode, int topK, RetrievalRequest request, CancellationToken ct)
    {
        var trace = await retriever.TraceAsync(query, mode, ct, request);
        var list = mode switch { RetrievalMode.Lexical => trace.Lexical, RetrievalMode.Dense => trace.Dense, _ => trace.Ranked };
        if (mode == RetrievalMode.Dense && !trace.DenseAvailable) throw new ArgumentException("semantic search is unavailable: " + (trace.DenseError ?? "Qdrant or the embedding model is not reachable"));
        var hits = list.Where(c => !request.Excludes(c)).Take(topK).ToList();
        var d = HybridRetriever.Diagnose(trace, hits.Count);
        d.Strategy = mode.ToString();
        return (hits, d);
    }

    /// <summary>Optional result filters (off by default: the owner's own searches are unrestricted).</summary>
    public Func<RetrievedChunk, bool>? Filter(string? folder, IReadOnlyCollection<string>? types)
    {
        if (folder is not { Length: > 0 } && types is not { Count: > 0 }) return null;
        var prefix = folder is { Length: > 0 } ? Relative(Resolve(folder)).ToLowerInvariant().TrimEnd('/') + "/" : null;
        var exts = types?.Select(t => t.StartsWith('.') ? t.ToLowerInvariant() : "." + t.ToLowerInvariant()).ToHashSet();
        return c =>
        {
            var path = c.SourceUri.StartsWith("file:", StringComparison.Ordinal) ? c.SourceUri[5..].ToLowerInvariant() : null;
            if (prefix is not null && (path is null || !path.StartsWith(prefix, StringComparison.Ordinal))) return true;
            if (exts is not null && (path is null || !exts.Contains(Path.GetExtension(path)))) return true;
            return false;
        };
    }

    // ---------- compatibility: list_directory ----------

    public string ListDirectory(string path)
    {
        var dir = Resolve(path);
        if (!Directory.Exists(dir)) throw new ArgumentException("no such directory in the vault: " + path);
        var sb = new StringBuilder();
        foreach (var d in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)) if (!Skipped(Relative(d))) sb.Append("[DIR] ").Append(Path.GetFileName(d)).Append('\n');
        foreach (var f in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) sb.Append("[FILE] ").Append(Path.GetFileName(f)).Append('\n');
        return sb.Length == 0 ? "(empty)" : sb.ToString().TrimEnd();
    }

    /// <summary>The filesystem server's directory_tree: JSON entries {name, type, children}. Capped (depth 4, 3,000 entries)
    /// because the vault is large; a truncated tree says so in its last entry.</summary>
    public string DirectoryTree(string path)
    {
        var dir = Resolve(path);
        if (!Directory.Exists(dir)) throw new ArgumentException("no such directory in the vault: " + path);
        var count = 0;
        var truncated = false;
        List<object> Walk(string d, int depth)
        {
            var list = new List<object>();
            foreach (var sub in Directory.EnumerateDirectories(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (Skipped(Relative(sub))) continue;
                if (++count > 3000) { truncated = true; return list; }
                list.Add(new { name = Path.GetFileName(sub), type = "directory", children = depth < 4 ? Walk(sub, depth + 1) : [] });
            }
            foreach (var f in Directory.EnumerateFiles(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (++count > 3000) { truncated = true; return list; }
                list.Add(new { name = Path.GetFileName(f), type = "file" });
            }
            return list;
        }
        var tree = Walk(dir, 1);
        if (truncated) tree.Add(new { name = "(truncated: more than 3000 entries; use list_directory or find_files)", type = "note" });
        return System.Text.Json.JsonSerializer.Serialize(tree);
    }

    /// <summary>Glob (* and ?) on file names under a folder, case-insensitive.</summary>
    public string SearchFilesGlob(string path, string pattern, CancellationToken ct)
    {
        var rx = new Regex("^" + Regex.Escape(pattern.Contains('*') || pattern.Contains('?') ? pattern : "*" + pattern + "*").Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
        var hits = FindFiles(null, path, null, null, null, ct).Where(h => rx.IsMatch(h.Name)).Take(500).Select(h => Path.Combine(VaultRoot, h.Path.Replace('/', Path.DirectorySeparatorChar))).ToList();
        return hits.Count == 0 ? "No matches found" : string.Join('\n', hits);
    }
}
