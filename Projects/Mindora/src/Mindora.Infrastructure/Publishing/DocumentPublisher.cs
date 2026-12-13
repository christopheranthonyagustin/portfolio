using System.Text.RegularExpressions;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

public sealed record DocumentPublishResult(string Outcome, string? NotePath, string Reason);

/// <summary>
/// Publishes knowledge extracted from documents (PDF/DOCX/XLSX) processed through RAG into the vault as one Markdown
/// note per document: provenance with a link to the source file, an outline, extractive key points with page
/// references, and links to related notes and the project. Before creating a note it checks that no existing note
/// already covers the document (a user note that links/embeds it, or a near-identical knowledge note). The summary is
/// extractive (quoted from the document), so nothing is invented.
/// </summary>
public sealed partial class DocumentPublisher(MindoraOptions options, Store store, VaultPaths vault, GeneratedNotes notes, ProjectRecords projects)
{
    public static string KeyFor(long sourceId) => $"document:{sourceId}";

    /// <param name="refreshRelated">Also rewrite a note whose only change is its "Related notes" list (used by repair-knowledge).</param>
    public DocumentPublishResult Publish(long sourceId, bool refreshRelated = false)
    {
        if (!options.Publishing.PublishDocuments) return new("skipped", null, "Document publishing is turned off.");
        var s = store.GetSource(sourceId);
        if (s is null || s.Kind != SourceKind.Document || s.Path is null) return new("skipped", null, "Not a document source.");
        if (s.LinkedToSourceId is not null) return new("skipped", null, "Duplicate of another document; the canonical copy carries the knowledge.");
        if (s.Status is not (SourceStatus.Chunked or SourceStatus.Indexed)) return new("skipped", null, $"Document is {s.Status}.");
        var chunks = store.ChunksForSource(sourceId);
        var text = string.Join("\n", chunks.Select(c => c.Text));
        if (text.Length < options.Publishing.MinDocumentChars) return new("skipped", null, $"Too little extracted text ({text.Length} chars) for a useful note.");

        var key = KeyFor(sourceId);
        var fileRel = vault.IsInside(s.Path) ? vault.ToRelative(s.Path) : null;

        // Duplicate prevention 1: a user note already covers this document (links or embeds the file).
        if (store.GetArtifactByKey(key) is null && fileRel is not null)
        {
            var fileName = Path.GetFileName(s.Path);
            var covering = store.Rows("""
                SELECT s.path FROM links l JOIN sources s ON s.id=l.from_source_id
                WHERE s.kind='VaultNote' AND s.status NOT IN ('Missing','Deleted') AND l.kind IN ('wikilink','embed')
                  AND (lower(l.target)=lower($n) OR lower(l.target)=lower($r)) LIMIT 1
                """, r => r.IsDBNull(0) ? null : r.GetString(0), ("$n", fileName), ("$r", fileRel)).FirstOrDefault();
            if (covering is not null)
            {
                store.Audit("document.covered_by_note", s.Identity, new { note = vault.ToRelative(covering) });
                return new("covered", vault.ToRelative(covering), $"Your note '{vault.ToRelative(covering)}' already links this document; no separate note created.");
            }
        }

        var project = ProjectRecords.ProjectOf(fileRel);
        var title = NoteBuilder.SafeFileName(DocumentTitle(s.Title, s.Path, project), 80);
        var sections = chunks.Select(c => c.Section).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(20).ToList();
        var points = KeyPoints(chunks).Take(12).ToList();
        var related = RelatedNotes(s, title, sections, points).Take(6).ToList();

        var core = new NoteBuilder()
            .Front("mindora_id", key)
            .Front("mindora_kind", "document-knowledge")
            .Front("source", fileRel ?? s.Path)
            .Front("source_version", s.Version)
            .Front("evidence_status", NoteBuilder.StatusLabel(EvidenceStatus.Unverified))
            .Front("tags", new[] { "mindora/document" });
        if (project is not null) core.Front("project", project);
        core.H1(title)
            .Callout("note", "Provenance",
                $"Extracted from {(fileRel is not null ? $"[[{fileRel}|{Path.GetFileName(s.Path)}]]" : $"`{s.Path}`")} (version {s.Version}). " +
                "Key points are quoted from the document, not rewritten. Verify against the original before relying on them.");
        if (project is not null) core.Para(projects.ProjectLine(project));
        if (sections.Count > 0) { core.H2("Outline"); core.Bullets(sections!); }
        if (points.Count > 0) { core.H2("Key points"); core.Bullets(points); }
        var coreText = core.Build();
        var fingerprint = Fingerprints.ContentFingerprint(Regex.Replace(coreText, @"\A---[\s\S]*?\n---\n", ""));

        // Related links are informative but change as the vault grows: they do not by themselves trigger a rewrite.
        var body = related.Count > 0 ? coreText.TrimEnd() + "\n\n## Related notes\n\n" + string.Join("\n", related.Select(r => "- " + r)) + "\n" : coreText;
        if (notes.IsUpToDate(key, fingerprint))
        {
            var art = store.GetArtifactByKey(key)!;
            var live = vault.Resolve(art.NotePath);
            if (!refreshRelated || File.Exists(live) && File.ReadAllText(live) == body) return new("unchanged", art.NotePath, "Document unchanged.");
        }

        // Duplicate prevention 2: a knowledge note already exists for another copy (or near-identical version) of this document.
        if (store.GetArtifactByKey(key) is null)
        {
            var sh = Fingerprints.Shingles(text);
            foreach (var other in store.ListArtifacts().Where(a => a.Kind == "DocumentKnowledge" && a.Status != "note-deleted"))
            {
                foreach (var otherRef in store.ArtifactSourceRefs(other.Id))
                {
                    var os = store.GetSourceByIdentity(otherRef);
                    if (os is null || os.Id == s.Id) continue;
                    var otherText = os.Fingerprint == s.Fingerprint ? text : store.GetRawText(os.Id);
                    if (otherText is null) continue;
                    var sim = os.Fingerprint == s.Fingerprint ? 1.0 : Fingerprints.Jaccard(sh, Fingerprints.Shingles(otherText));
                    if (sim < options.Dedup.NearDuplicateThreshold) continue;
                    store.AddArtifactSource(other.Id, s.Identity, "duplicate-document");
                    if (other.Status is "source-missing" or "source-deleted")
                    {
                        // The knowledge is supported again, by this copy.
                        store.SetArtifactStatus(other.Id, "current", null);
                        store.ResolveFlags(other.CanonicalKey);
                    }
                    store.Audit("document.linked", s.Identity, new { note = other.NotePath, similarity = sim });
                    return new("linked", other.NotePath, $"Same content as the document behind '{other.NotePath}' ({sim:P0}); linked as an additional source.");
                }
            }
        }

        var folder = options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/Documents" + (project is not null ? "/" + NoteBuilder.SafeFileName(project, 60) : "");
        var rel = UniquePath(folder, title, key);

        // Quality gate: a note without quoted key points, provenance or content is not published as a success.
        var gate = Core.Quality.NoteQuality.ValidateGenerated(body, "document-knowledge");
        if (!gate.Ok)
        {
            var nr = notes.RecordNeedsReview(key, "DocumentKnowledge", title, rel, fingerprint, gate, [(s.Identity, "document")]);
            return new(nr.Outcome, nr.RelativePath, nr.Reason);
        }
        var (result, path) = notes.Publish(key, "DocumentKnowledge", title, rel, body, fingerprint, $"document {s.Identity} v{s.Version}", [(s.Identity, "document")]);
        return new(result.Outcome, path, result.Reason);
    }

    /// <summary>
    /// A title that says what the document is. PDF/Office metadata titles such as "(anonymous)", "Untitled" or
    /// "Microsoft Word - X.docx" are not used, and a generic file name ("srs", "readme") gets its project or folder in front.
    /// </summary>
    public static string DocumentTitle(string? metadataTitle, string path, string? project)
    {
        var fileTitle = Path.GetFileNameWithoutExtension(path);
        var t = (metadataTitle ?? "").Trim();
        t = Regex.Replace(t, @"^Microsoft (Word|Excel|PowerPoint)\s*-\s*", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\.(docx?|xlsx?|pptx?|pdf)$", "", RegexOptions.IgnoreCase).Trim();
        if (t.Length < 3 || JunkTitle().IsMatch(t)) t = fileTitle;
        if (t.Length < 5 || GenericTitle().IsMatch(t))
        {
            var context = project ?? Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
            if (context.Length > 0 && !t.Contains(context, StringComparison.OrdinalIgnoreCase)) t = $"{context} - {t}";
        }
        return t;
    }

    [GeneratedRegex(@"^(\(?anonymous\)?|untitled( document)?|document\d*|book\d*|presentation\d*|slide \d+|powerpoint presentation|title|no title|unknown|new document)$", RegexOptions.IgnoreCase)]
    private static partial Regex JunkTitle();

    [GeneratedRegex(@"^(srs|sdd|readme|document|doc|notes?|draft|spec|specification|requirements?|index|overview|report|summary|final|v\d+(\.\d+)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericTitle();

    private string UniquePath(string folder, string title, string key)
    {
        var rel = $"{folder}/{NoteBuilder.SafeFileName(title)}.md";
        var full = vault.Resolve(rel);
        if (!File.Exists(full)) return rel;
        if (Core.Obsidian.ObsidianParser.Parse(File.ReadAllText(full)).MindoraId == key) return rel;
        return $"{folder}/{NoteBuilder.SafeFileName(title, 70)} ({Fingerprints.Sha256(key)[..6]}).md";
    }

    /// <summary>First informative sentence of each part of the document, with its page or sheet.</summary>
    private static IEnumerable<string> KeyPoints(IEnumerable<Store.ChunkRow> chunks)
    {
        var seen = new HashSet<string>();
        foreach (var c in chunks)
        {
            var sentence = SentenceSplit().Split(Regex.Replace(c.Text, @"\s+", " "))
                .Select(x => x.Trim()).FirstOrDefault(x => x.Length is >= 50 and <= 400 && x.Count(char.IsLetter) > x.Length / 2);
            if (sentence is null || !seen.Add(Fingerprints.ContentFingerprint(sentence))) continue;
            var loc = c.Page is not null ? $" (p. {c.Page})" : c.Sheet is not null ? $" (sheet {c.Sheet})" : "";
            yield return "“" + sentence.Replace("[[", "[ [").Replace("]]", "] ]") + "”" + loc;
        }
    }

    /// <summary>
    /// Existing notes about the same subject (lexical match on title and section names), as wikilinks. Only notes of the
    /// same project (or, outside Projects/, the same top-level folder) qualify: a lexical match on a generic word such as
    /// "requirements" must not link one project's SRS to another project's documents. Backup, superseded and archive
    /// copies, Mindora's own notes and the project's canonical note (already linked as "Project:") are left out.
    /// </summary>
    private IEnumerable<string> RelatedNotes(SourceRow s, string title, IEnumerable<string?> sections, IEnumerable<string> points)
    {
        var ownRel = vault.ToRelative(s.Path!);
        var project = ProjectRecords.ProjectOf(ownRel);
        // The query uses the document's own words (title, outline and its first quoted sentences), searched only among the
        // notes and documents of the same project when it has one, so generic words cannot pull in other projects.
        var query = title + " " + string.Join(" ", sections.Take(5)) + " " + string.Join(" ", points.Take(3)).Replace("“", " ").Replace("”", " ");
        query = query.Length > 600 ? query[..600] : query;
        List<long>? scope = null;
        if (project is not null)
        {
            var prefix = Path.Combine(vault.Root, "Projects", project) + Path.DirectorySeparatorChar;
            scope = store.Rows("SELECT id, path FROM sources WHERE kind IN ('VaultNote','Document') AND path IS NOT NULL AND status NOT IN ('Missing','Deleted')",
                    r => (Id: r.GetInt64(0), Path: r.GetString(1)))
                .Where(x => x.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && x.Id != s.Id).Select(x => x.Id).ToList();
            if (scope.Count == 0) yield break;
        }
        var hits = store.LexicalSearch(query, 30, scope);
        var seen = new HashSet<long> { s.Id };
        var topFolder = ownRel.Contains('/') ? ownRel[..ownRel.IndexOf('/')] : null;
        var canonical = project is not null ? projects.CanonicalNote(project) : null;
        var knowledge = options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/";
        foreach (var h in hits)
        {
            if (!seen.Add(h.SourceId)) continue;
            if (h.Kind is not (SourceKind.VaultNote or SourceKind.Document)) continue;
            var src = store.GetSource(h.SourceId);
            if (src?.Path is null || !vault.IsInside(src.Path) || src.Status is SourceStatus.Missing or SourceStatus.Deleted) continue;
            var rel = vault.ToRelative(src.Path);
            if (rel.StartsWith(knowledge, StringComparison.OrdinalIgnoreCase) || ProjectRecords.IsArchive(rel) || ProjectRecords.IsThirdParty(rel)) continue;
            if (project is not null ? !string.Equals(ProjectRecords.ProjectOf(rel), project, StringComparison.OrdinalIgnoreCase)
                : topFolder is null || ProjectRecords.ProjectOf(rel) is not null || !rel.StartsWith(topFolder + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (canonical is not null && rel.Equals(canonical + ".md", StringComparison.OrdinalIgnoreCase)) continue;
            var name = rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(rel) : Path.GetFileName(rel);
            // "README" says nothing in a list of links: name its folder too.
            if (Regex.IsMatch(Path.GetFileNameWithoutExtension(rel), @"^(readme|index|overview)$", RegexOptions.IgnoreCase))
                name = Path.GetFileName(Path.GetDirectoryName(rel.Replace('/', Path.DirectorySeparatorChar))) + " " + name;
            yield return rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? $"[[{rel[..^3]}|{name}]]" : $"[[{rel}|{name}]]";
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+")] private static partial Regex SentenceSplit();
}
