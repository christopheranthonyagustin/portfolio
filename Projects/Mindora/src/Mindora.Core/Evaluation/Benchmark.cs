using System.Text.Json;
using System.Text.Json.Serialization;
using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Core.Evaluation;

/// <summary>
/// A versioned retrieval benchmark: queries with graded relevance judgments, reviewed embedding similarity pairs and,
/// for the fixture corpus, the documents themselves. Expectations change only with a new version and a changelog entry
/// that says why (enforced by <see cref="BenchmarkGuard"/>).
/// </summary>
public sealed class BenchmarkDataset
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>"fixture" (documents below, materialized into a temporary vault) or "vault" (the real vault).</summary>
    public string Corpus { get; set; } = "fixture";
    public ReviewInfo Review { get; set; } = new();
    public List<ChangelogEntry> Changelog { get; set; } = [];
    public List<BenchmarkQuery> Queries { get; set; } = [];
    public List<SimilarityPair> SimilarityPairs { get; set; } = [];
    public List<FixtureDocument> Documents { get; set; } = [];

    [JsonIgnore] public string ContentHash { get; private set; } = "";
    [JsonIgnore] public string? Path { get; private set; }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static BenchmarkDataset Load(string path)
    {
        var text = File.ReadAllText(path);
        var d = JsonSerializer.Deserialize<BenchmarkDataset>(text, Json) ?? throw new InvalidDataException($"Empty benchmark dataset '{path}'.");
        d.Path = System.IO.Path.GetFullPath(path);
        // Hash of the parsed content (formatting and comments do not count as a change).
        d.ContentHash = Fingerprints.Sha256(JsonSerializer.Serialize(d, Json))[..16];
        var problems = d.Validate();
        if (problems.Count > 0) throw new InvalidDataException($"Benchmark dataset '{path}' is invalid:\n - " + string.Join("\n - ", problems));
        return d;
    }

    public List<string> Validate()
    {
        var p = new List<string>();
        if (string.IsNullOrWhiteSpace(Id)) p.Add("id is required");
        if (string.IsNullOrWhiteSpace(Version)) p.Add("version is required");
        if (Corpus is not ("fixture" or "vault")) p.Add("corpus must be 'fixture' or 'vault'");
        if (!Changelog.Any(c => c.Version == Version)) p.Add($"changelog has no entry for version {Version} (every version needs a dated entry with a justification)");
        foreach (var c in Changelog.Where(c => string.IsNullOrWhiteSpace(c.Justification))) p.Add($"changelog entry {c.Version} has no justification");
        var ids = new HashSet<string>();
        foreach (var q in Queries)
        {
            if (!ids.Add(q.Id)) p.Add($"duplicate query id {q.Id}");
            if (string.IsNullOrWhiteSpace(q.Query)) p.Add($"query {q.Id} has no text");
            if (q.Type != QueryTypes.Negative && q.Relevant.Count == 0) p.Add($"query {q.Id} has no relevance judgments (use type 'negative' for queries with no answer)");
            if (q.Type == QueryTypes.Negative && q.Relevant.Count > 0) p.Add($"negative query {q.Id} must not have judgments");
            if (!QueryTypes.All.Contains(q.Type)) p.Add($"query {q.Id}: unknown type '{q.Type}'");
            if (q.Category is not null && !SourceCategories.All.Contains(q.Category)) p.Add($"query {q.Id}: unknown category '{q.Category}'");
            foreach (var j in q.Relevant)
            {
                if (string.IsNullOrWhiteSpace(j.Source)) p.Add($"query {q.Id}: judgment without source");
                if (j.Grade is < 1 or > 3) p.Add($"query {q.Id}: grade must be 1-3");
            }
        }
        foreach (var s in SimilarityPairs.Where(s => s.Label is not ("positive" or "negative"))) p.Add($"similarity pair '{s.A}' / '{s.B}': label must be positive or negative");
        if (Corpus == "fixture" && Documents.Count == 0) p.Add("a fixture dataset needs documents");
        return p;
    }

    public int ReviewedQueries => Queries.Count(q => q.ReviewStatus == "reviewed");
}

public sealed class ReviewInfo
{
    /// <summary>"reviewed", "draft" (pending human review) or "author-reviewed".</summary>
    public string Status { get; set; } = "draft";
    public string? Reviewer { get; set; }
    public string? ReviewedAt { get; set; }
    public string? Notes { get; set; }
}

public sealed class ChangelogEntry
{
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public string Change { get; set; } = "";
    public string Justification { get; set; } = "";
}

public static class QueryTypes
{
    public const string Keyword = "keyword";
    public const string Semantic = "semantic";
    public const string Paraphrase = "paraphrase";
    public const string Synonym = "synonym";
    public const string Abbreviation = "abbreviation";
    public const string Domain = "domain";
    public const string Multilingual = "multilingual";
    public const string MultiHop = "multi-hop";
    public const string Exact = "exact";
    public const string Negative = "negative";
    public static readonly HashSet<string> All = [Keyword, Semantic, Paraphrase, Synonym, Abbreviation, Domain, Multilingual, MultiHop, Exact, Negative];
}

public sealed class BenchmarkQuery
{
    public string Id { get; set; } = "";
    public string Query { get; set; } = "";
    /// <summary>Source category the query is about (defaults to the category of its first judgment's source).</summary>
    public string? Category { get; set; }
    public string Type { get; set; } = QueryTypes.Semantic;
    /// <summary>Strategy the router should choose (no_retrieval, direct_lookup, hybrid, graph, agentic), for the routing suite.</summary>
    public string? ExpectedStrategy { get; set; }
    public List<Judgment> Relevant { get; set; } = [];
    /// <summary>The judgments come from sources that disagree; context assembly must keep both sides.</summary>
    public bool Conflict { get; set; }
    public string ReviewStatus { get; set; } = "draft";
    public string? Notes { get; set; }
}

/// <summary>
/// Expected evidence, independent of chunk ids: a chunk satisfies it when it comes from <see cref="Source"/> (vault-relative
/// path, or an identity such as conv:…), lies under <see cref="Section"/> when given, and contains <see cref="Contains"/> when given.
/// </summary>
public sealed class Judgment
{
    public string Source { get; set; } = "";
    public string? Section { get; set; }
    public string? Contains { get; set; }
    /// <summary>3 = answers the question, 2 = essential supporting evidence, 1 = related/background.</summary>
    public int Grade { get; set; } = 2;

    /// <summary>Evidence an answer cannot do without (grade 2-3); used for context coverage.</summary>
    [JsonIgnore] public bool Required => Grade >= 2;

    public string SourceIdentity
    {
        get
        {
            var s = Source.Replace('\\', '/').ToLowerInvariant();
            return s.StartsWith("file:") || s.StartsWith("conv:") || s.StartsWith("web:") ? s : "file:" + s;
        }
    }

    public bool IsSatisfiedBy(RetrievedChunk c) => IsSatisfiedBy(c.SourceUri, c.Section, c.Text);

    public bool IsSatisfiedBy(string sourceUri, string? section, string text)
    {
        if (!string.Equals(sourceUri, SourceIdentity, StringComparison.OrdinalIgnoreCase)) return false;
        if (Section is { Length: > 0 } && !InSection(Section, section, text)) return false;
        if (Contains is { Length: > 0 } && !Fingerprints.Normalize(text).Contains(Fingerprints.Normalize(Contains))) return false;
        return true;
    }

    /// <summary>
    /// A chunk lies under a section when its heading path names it, or when the section's heading is carried inside the chunk
    /// text (a Markdown heading line, or the bold heading the structural chunker writes when it merges small sections and the
    /// chunk's path becomes their common parent). Without the second rule a merged chunk could never satisfy a section judgment.
    /// </summary>
    public static bool InSection(string expected, string? section, string text)
    {
        if (section is not null && section.Contains(expected, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#') && line.Contains(expected, StringComparison.OrdinalIgnoreCase)) return true;
            if (line.StartsWith("**") && line.EndsWith("**") && line.Length > 4 && line.Contains(expected, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public override string ToString() => Source + (Section is null ? "" : " § " + Section) + (Contains is null ? "" : $" ∋ \"{Contains}\"") + $" (g{Grade})";
}

public sealed class SimilarityPair
{
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    /// <summary>positive (should be similar) or negative (should not).</summary>
    public string Label { get; set; } = "positive";
    /// <summary>paraphrase, synonym, abbreviation, domain, multilingual, unrelated, near-miss.</summary>
    public string Kind { get; set; } = "paraphrase";
    public string ReviewStatus { get; set; } = "draft";
}

/// <summary>A document of the fixture corpus. Binary formats are generated from the text at run time.</summary>
public sealed class FixtureDocument
{
    /// <summary>Vault-relative path, e.g. Notes/Backups.md or Docs/Manual.pdf.</summary>
    public string Path { get; set; } = "";
    /// <summary>Markdown/plain text (notes, docx paragraphs with "# " headings and "|" tables).</summary>
    public string? Content { get; set; }
    /// <summary>PDF pages.</summary>
    public List<string>? Pages { get; set; }
    /// <summary>Spreadsheet sheets: name → rows of cells (first row = header).</summary>
    public Dictionary<string, List<List<string>>>? Sheets { get; set; }
}

public static class BenchmarkGuard
{
    /// <summary>
    /// Refuses a dataset whose content changed while its version did not (expectations must not be edited in place to
    /// make a failing implementation pass). <paramref name="knownHashes"/> holds the hashes previously recorded for this id+version.
    /// </summary>
    public static string? CheckUnchanged(BenchmarkDataset d, IEnumerable<string> knownHashes)
    {
        var known = knownHashes.Distinct().ToList();
        if (known.Count == 0 || known.Contains(d.ContentHash)) return null;
        return $"Benchmark '{d.Id}' version {d.Version} was changed after it was used (recorded hash {known[0]}, now {d.ContentHash}). " +
               "Expectations may only change with a new version and a changelog entry that justifies the change; results of different versions are not compared.";
    }
}

/// <summary>Source categories used for per-category metrics.</summary>
public static class SourceCategories
{
    public const string Markdown = "markdown";
    public const string Pdf = "pdf";
    public const string Docx = "docx";
    public const string AiConversation = "ai-conversation";
    public const string TechnicalDoc = "technical-doc";
    public const string StructuredData = "structured-data";
    public const string MediaDerived = "media-derived";
    public const string Other = "other";
    public static readonly string[] All = [Markdown, Pdf, Docx, AiConversation, TechnicalDoc, StructuredData, MediaDerived, Other];

    /// <summary>Category of a source from its identity, kind and (for notes) the start of its text.</summary>
    public static string Classify(string identity, SourceKind kind, string? textStart = null)
    {
        var id = identity.ToLowerInvariant();
        if (kind == SourceKind.ConversationTurn || id.StartsWith("conv:")) return AiConversation;
        if (kind is SourceKind.Image or SourceKind.Audio or SourceKind.Video) return MediaDerived;
        var ext = System.IO.Path.GetExtension(id);
        switch (ext)
        {
            case ".pdf": return Pdf;
            case ".docx": return Docx;
            case ".xlsx" or ".xlsm" or ".csv" or ".tsv": return StructuredData;
            case ".txt" when id.Contains("transcript"): return MediaDerived;
        }
        if (ext is ".md" or ".txt")
        {
            var head = textStart is null ? "" : textStart[..Math.Min(textStart.Length, 1500)].ToLowerInvariant();
            if (head.Contains("conversation_id:") || head.Contains("captured from a ") && head.Contains("conversation")) return AiConversation;
            if (head.Contains("source_kind: \"media") || head.Contains("source_kind: media") || head.Contains("transcript:") || id.Contains("/transcripts/")) return MediaDerived;
            if (id.Contains("/docs/") || id.Contains("/adr/") || id.Contains("readme") || id.Contains("architecture") || id.Contains("/api/") || id.Contains("technical")
                || id.Contains("/specs/") || id.Contains("design")) return TechnicalDoc;
            return Markdown;
        }
        return Other;
    }
}
