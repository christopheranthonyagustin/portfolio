using System.Text;
using System.Text.Json;
using Mindora.Core.Options;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Quality;

/// <summary>
/// Read-only coverage and graph report: what is on disk, what Mindora discovered, extracted, chunked, embedded and
/// linked, and what it left out and why. It reads files and the database only; it writes nothing but its own report.
/// It never includes note or document text, so it is safe to share.
/// </summary>
public sealed class CoverageReport(MindoraOptions options, Store store, VaultScanner scanner)
{
    public sealed record FileGroup(string Category, int OnDisk, int Eligible, Dictionary<string, int> Excluded);
    public sealed record SourceLine(long Id, string Identity, string Kind, string Category, string Status, int Chunks, int ChunksEmbedded, bool LinkedDuplicate, string? Error);
    public sealed record GraphStats(Dictionary<string, int> NodesByKind, int Chunks, int Tags, int Aliases, Dictionary<string, int> EdgesByKind,
        int EdgesResolved, int EdgesUnresolved, int EdgesFromGenerated, int OrphanNotes, int OrphanDocuments, List<string> TopUnresolvedTargets, string EntityModel);
    public sealed record Report(string Vault, DateTime GeneratedAt, List<FileGroup> Files, Dictionary<string, Dictionary<string, int>> RegistryByCategory,
        List<string> EligibleButNotRegistered, List<string> RegisteredButNotOnDisk, List<SourceLine> Failed, List<SourceLine> IndexedWithoutChunks,
        int ChunksWithoutEmbedding, int LinkedDuplicates, Dictionary<string, int> ClassificationCounts, GraphStats Graph);

    private static readonly HashSet<string> NotWalked = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules" };

    public static string CategoryOf(string ext) => ext.ToLowerInvariant() switch
    {
        ".md" or ".markdown" => "markdown note",
        ".pdf" => "pdf",
        ".docx" or ".doc" => "word",
        ".xlsx" or ".xlsm" or ".xls" or ".csv" => "spreadsheet",
        ".pptx" or ".ppt" => "presentation",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".svg" or ".psd" => "image",
        ".mp3" or ".wav" or ".m4a" or ".ogg" or ".flac" or ".aac" or ".wma" => "audio",
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" => "video",
        ".txt" or ".rst" or ".log" => "plain text",
        ".html" or ".htm" => "html",
        _ => "code and other"
    };

    /// <summary>Path-based classification (not content understanding; it says so in the report).</summary>
    public static string Classify(string identity, string kind)
    {
        var p = identity.ToLowerInvariant();
        if (kind == "ConversationTurn") return "AI conversation";
        if (kind == "GeneratedNote" || p.Contains("/mindora/knowledge/")) return "Mindora generated knowledge";
        if (ProjectRecords.IsThirdParty(p.Replace("file:", ""))) return "third-party library docs";
        if (Core.Retrieval.PersonalVocabulary.LooksLikePersonalRecord(p)) return p.StartsWith("file:projects/") ? "someone else's CV or profile (in a project)" : "personal record (CV, profile)";
        if (p.StartsWith("file:certifications/")) return "certification";
        if (p.Contains("/_bk/") || p.Contains("/superseded/") || p.Contains("/archive")) return "backup or superseded copy";
        if (p.StartsWith("file:learning/") || p.Contains("/learning/") || p.Contains("course")) return "learning record";
        if (p.Contains("/adr/") || p.Contains("decision")) return "technical decision";
        if (p.StartsWith("file:projects/") || p.StartsWith("file:project-manager/")) return "project documentation";
        return "other";
    }

    public Report Run()
    {
        var root = Path.GetFullPath(options.VaultPath);
        var groups = new Dictionary<string, (int OnDisk, int Eligible, Dictionary<string, int> Excluded)>();
        var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noteExt = options.Vault.NoteExtensions.Concat(options.Vault.DocumentExtensions).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedNames = options.Vault.ExcludedDirectoryNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notWalkedCount = 0;

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> subdirs, files;
            try { subdirs = Directory.EnumerateDirectories(dir).ToList(); files = Directory.EnumerateFiles(dir).ToList(); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { continue; }
            foreach (var s in subdirs)
            {
                if (NotWalked.Contains(Path.GetFileName(s))) { notWalkedCount++; continue; }
                if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;
                stack.Push(s);
            }
            foreach (var f in files)
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                var ext = Path.GetExtension(f);
                var cat = CategoryOf(ext);
                if (!groups.TryGetValue(cat, out var g)) g = (0, 0, new Dictionary<string, int>());
                g.OnDisk++;
                string? reason = null;
                var parts = rel.Split('/');
                if (!noteExt.Contains(ext)) reason = "type not ingested from the vault";
                else if (parts.Take(parts.Length - 1).Any(excludedNames.Contains)) reason = "build, dependency or app folder";
                else if (options.Vault.ExcludeThirdPartyDocs && ProjectRecords.IsThirdParty(rel)) reason = "third-party library docs";
                else if (scanner.IsExcluded(rel)) reason = "excluded path (settings)";
                else if (new FileInfo(f).Length > (ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ? options.Vault.MaxNoteBytes : options.Vault.MaxDocumentBytes)) reason = "larger than the size limit";
                if (reason is null) { g.Eligible++; eligible.Add(rel.ToLowerInvariant()); }
                else g.Excluded[reason] = g.Excluded.GetValueOrDefault(reason) + 1;
                groups[cat] = g;
            }
        }

        using var c = store.Db.Open();
        var chunkCounts = Db.Query(c, "SELECT source_id, COUNT(*), SUM(CASE WHEN v.chunk_id IS NULL THEN 0 ELSE 1 END) FROM chunks ch LEFT JOIN vector_sync v ON v.chunk_id=ch.id GROUP BY source_id",
            r => (Id: r.GetInt64(0), N: r.GetInt32(1), E: r.GetInt32(2))).ToDictionary(x => x.Id);
        var sources = Db.Query(c, "SELECT id, identity, kind, status, linked_to_source_id IS NOT NULL, error, path FROM sources",
            r => (Id: r.GetInt64(0), Identity: r.GetString(1), Kind: r.GetString(2), Status: r.GetString(3), Linked: r.GetBoolean(4), Error: r.IsDBNull(5) ? null : r.GetString(5), Path: r.IsDBNull(6) ? null : r.GetString(6)));
        SourceLine Line((long Id, string Identity, string Kind, string Status, bool Linked, string? Error, string? Path) s)
        {
            var cc = chunkCounts.GetValueOrDefault(s.Id);
            return new(s.Id, s.Identity, s.Kind, Classify(s.Identity, s.Kind), s.Status, cc.N, cc.E, s.Linked, s.Error);
        }
        var lines = sources.Select(Line).ToList();

        var registeredRel = sources.Where(s => s.Identity.StartsWith("file:", StringComparison.Ordinal)).Select(s => s.Identity[5..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notRegistered = eligible.Where(e => !registeredRel.Contains(e)).OrderBy(e => e).ToList();
        var notOnDisk = sources.Where(s => s.Path is not null && s.Status is not ("Missing" or "Deleted") && !File.Exists(s.Path)).Select(s => s.Identity).OrderBy(x => x).ToList();

        var byCat = lines.GroupBy(l => l.Kind + " / " + l.Category)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.LinkedDuplicate ? "linked duplicate" : x.Status).ToDictionary(x => x.Key, x => x.Count()));

        // Graph
        var edges = Db.Query(c, "SELECT l.kind, l.target_source_id IS NOT NULL, s.kind, l.target FROM links l JOIN sources s ON s.id=l.from_source_id",
            r => (Kind: r.GetString(0), Resolved: r.GetBoolean(1), FromKind: r.GetString(2), Target: r.GetString(3)));
        var connected = Db.Query(c, "SELECT from_source_id FROM links WHERE target_source_id IS NOT NULL UNION SELECT target_source_id FROM links WHERE target_source_id IS NOT NULL",
            r => r.GetInt64(0)).ToHashSet();
        var live = sources.Where(s => !s.Linked && s.Status is not ("Missing" or "Deleted" or "Skipped" or "Failed" or "Unsupported")).ToList();
        var graph = new GraphStats(
            live.GroupBy(s => s.Kind).ToDictionary(g => g.Key, g => g.Count()),
            Db.Scalar<long>(c, "SELECT COUNT(*) FROM chunks") is var n ? (int)n : 0,
            (int)Db.Scalar<long>(c, "SELECT COUNT(*) FROM tags"),
            (int)Db.Scalar<long>(c, "SELECT COUNT(*) FROM aliases"),
            edges.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count()),
            edges.Count(e => e.Resolved), edges.Count(e => !e.Resolved && e.Kind != "url"), edges.Count(e => e.FromKind == "GeneratedNote" && e.Resolved),
            live.Count(s => s.Kind == "VaultNote" && !connected.Contains(s.Id)),
            live.Count(s => s.Kind == "Document" && !connected.Contains(s.Id)),
            edges.Where(e => !e.Resolved && e.Kind != "url").GroupBy(e => e.Target, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(15).Select(g => $"{g.Key} ({g.Count()})").ToList(),
            "Nodes are files (notes, documents, conversation turns, generated notes) with their chunks, tags and aliases; edges are the " +
            "wikilinks, embeds and Markdown links written in notes. There are no person, project, skill or concept entity nodes, and no " +
            "relationship is inferred from similar words or embeddings.");

        return new Report(root, DateTime.Now,
            groups.OrderByDescending(g => g.Value.OnDisk).Select(g => new FileGroup(g.Key, g.Value.OnDisk, g.Value.Eligible, g.Value.Excluded)).ToList()
                .Append(new FileGroup("(folders not walked: .git, node_modules)", notWalkedCount, 0, [])).ToList(),
            byCat, notRegistered, notOnDisk,
            lines.Where(l => l.Status == "Failed").OrderBy(l => l.Identity).ToList(),
            lines.Where(l => !l.LinkedDuplicate && l.Status == "Indexed" && l.Chunks == 0).ToList(),
            lines.Sum(l => l.Chunks - l.ChunksEmbedded),
            lines.Count(l => l.LinkedDuplicate),
            lines.Where(l => !l.LinkedDuplicate).GroupBy(l => l.Category).ToDictionary(g => g.Key, g => g.Count()),
            graph);
    }

    public static string ToJson(Report r) => JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true });

    public static string ToMarkdown(Report r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Mindora coverage and graph report").AppendLine();
        sb.AppendLine($"Vault `{r.Vault}`, generated {r.GeneratedAt:yyyy-MM-dd HH:mm}. Read-only; no note or document text is included.").AppendLine();
        sb.AppendLine("## Files on disk").AppendLine().AppendLine("| Category | On disk | Eligible | Left out (reason: count) |").AppendLine("|---|---:|---:|---|");
        foreach (var f in r.Files) sb.AppendLine($"| {f.Category} | {f.OnDisk} | {f.Eligible} | {string.Join("; ", f.Excluded.OrderByDescending(x => x.Value).Select(x => $"{x.Key}: {x.Value}"))} |");
        sb.AppendLine().AppendLine("## Registry by kind and classification").AppendLine().AppendLine("| Kind / classification | Status counts |").AppendLine("|---|---|");
        foreach (var (k, v) in r.RegistryByCategory.OrderBy(x => x.Key)) sb.AppendLine($"| {k} | {string.Join(", ", v.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}"))} |");
        sb.AppendLine().AppendLine("Classification is path-based (folder and file names), not an understanding of the content.").AppendLine();
        sb.AppendLine($"## Gaps").AppendLine();
        sb.AppendLine($"- Eligible on disk but not registered: {r.EligibleButNotRegistered.Count}");
        foreach (var x in r.EligibleButNotRegistered.Take(25)) sb.AppendLine($"  - `{x}`");
        sb.AppendLine($"- Registered but no longer on disk (and not yet marked missing): {r.RegisteredButNotOnDisk.Count}");
        foreach (var x in r.RegisteredButNotOnDisk.Take(25)) sb.AppendLine($"  - `{x}`");
        sb.AppendLine($"- Indexed sources with no chunks: {r.IndexedWithoutChunks.Count}");
        foreach (var x in r.IndexedWithoutChunks.Take(25)) sb.AppendLine($"  - `{x.Identity}`");
        sb.AppendLine($"- Chunks without an embedding: {r.ChunksWithoutEmbedding}");
        sb.AppendLine($"- Linked duplicates (same content as another file; one copy is indexed): {r.LinkedDuplicates}");
        sb.AppendLine($"- Extraction failures: {r.Failed.Count}");
        foreach (var x in r.Failed) sb.AppendLine($"  - `{x.Identity}`: {x.Error}");
        sb.AppendLine().AppendLine("## Graph").AppendLine();
        var g = r.Graph;
        sb.AppendLine($"- Nodes (live sources): {string.Join(", ", g.NodesByKind.Select(x => $"{x.Key} {x.Value}"))}; chunks {g.Chunks}; tags {g.Tags}; aliases {g.Aliases}");
        sb.AppendLine($"- Edges: {string.Join(", ", g.EdgesByKind.Select(x => $"{x.Key} {x.Value}"))}; resolved {g.EdgesResolved} (of which from Mindora's own notes {g.EdgesFromGenerated}); unresolved internal links {g.EdgesUnresolved} (external URLs are not graph edges)");
        sb.AppendLine($"- Orphans (no resolved link in or out): notes {g.OrphanNotes}, documents {g.OrphanDocuments}");
        sb.AppendLine($"- Most frequent unresolved targets: {string.Join(", ", g.TopUnresolvedTargets)}");
        sb.AppendLine($"- What the graph is: {g.EntityModel}");
        return sb.ToString();
    }
}
