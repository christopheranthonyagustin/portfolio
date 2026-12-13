using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Ingestion;

/// <summary>A reference to a file that came with an external record. Mindora keeps the reference; it downloads nothing.</summary>
public sealed record ExternalAttachment
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
    [JsonPropertyName("contentType")] public string? ContentType { get; init; }
}

/// <summary>
/// A normalized record from outside Mindora (sent by n8n: a mail, a message, a form). Mindora has no Gmail or Messenger
/// connector of its own: n8n reads those and sends this shape.
/// </summary>
public sealed record ExternalRecord
{
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("externalId")] public string ExternalId { get; init; } = "";
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("content")] public string Content { get; init; } = "";
    [JsonPropertyName("timestamp")] public string? Timestamp { get; init; }
    [JsonPropertyName("metadata")] public Dictionary<string, JsonElement>? Metadata { get; init; }
    [JsonPropertyName("attachments")] public List<ExternalAttachment>? Attachments { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; init; }
}

public sealed record ExternalResult(string Outcome, string? NotePath, int Revision, string? SourceIdentity, string? Error = null)
{
    public bool Ok => Error is null;
}

/// <summary>
/// Receives normalized external records. Each record is written once as an evidence note under
/// <c>{Knowledge}/Evidence/External/{source}/</c> and then goes through the one ingestion pipeline (dedup, chunking,
/// indexing) and, when extraction is on, the one knowledge extraction and reconciliation. There is no second pipeline.
/// <list type="bullet">
/// <item>The same idempotency key again: nothing happens ("duplicate").</item>
/// <item>The same source and external id with the same content: nothing happens ("unchanged").</item>
/// <item>The same source and external id with new content: a new revision note that links the previous one. The previous
/// note is never changed or deleted.</item>
/// </list>
/// The note is the owner's evidence, not Mindora's output: it is indexed as a vault note and is "unverified".
/// </summary>
public sealed partial class ExternalRecords(MindoraOptions options, Store store, VaultPaths vault, VaultWriter writer, IngestionPipeline pipeline)
{
    public const int MaxContentChars = 200_000;
    private string Knowledge => options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/');

    public static string KeyFor(string source, string externalId, int revision) => $"external:{source}:{externalId}:{revision}";

    public static string? Validate(ExternalRecord r)
    {
        if (!SourceName().IsMatch(r.Source ?? "")) return "source must be 1-40 characters: letters, digits, '-', '_' or '.'";
        if (string.IsNullOrWhiteSpace(r.ExternalId) || r.ExternalId.Length > 200) return "externalId is required (at most 200 characters)";
        if (string.IsNullOrWhiteSpace(r.Content)) return "content is required";
        if (r.Content.Length > MaxContentChars) return $"content is longer than {MaxContentChars} characters";
        if (r.IdempotencyKey is { Length: > 200 }) return "idempotencyKey is longer than 200 characters";
        if (r.Title is { Length: > 300 }) return "title is longer than 300 characters";
        if (r.Url is { Length: > 0 } u && !Uri.TryCreate(u, UriKind.Absolute, out _)) return "url is not an absolute URL";
        if (r.Attachments is { Count: > 100 }) return "at most 100 attachments";
        return null;
    }

    public async Task<ExternalResult> ReceiveAsync(ExternalRecord r, CancellationToken ct)
    {
        if (Validate(r) is { } error) return new("rejected", null, 0, null, error);
        var source = r.Source.Trim().ToLowerInvariant();
        var externalId = r.ExternalId.Trim();
        var contentHash = Fingerprints.Sha256(r.Content.Replace("\r\n", "\n").Trim());
        var key = string.IsNullOrWhiteSpace(r.IdempotencyKey) ? $"{source}:{externalId}:{contentHash}" : r.IdempotencyKey.Trim();

        (int Revision, string ContentHash, string NotePath)? previous;
        using (var c = store.Db.Open())
        {
            if (Db.Query(c, "SELECT revision, note_path FROM external_records WHERE idempotency_key=$k", x => (x.GetInt32(0), x.GetString(1)), ("$k", key)).FirstOrDefault() is { Item2: not null } dup)
            {
                store.Audit("external.duplicate", key, new { source, externalId });
                return new("duplicate", dup.Item2, dup.Item1, null);
            }
            previous = Db.Query(c, "SELECT revision, content_hash, note_path FROM external_records WHERE source=$s AND external_id=$e ORDER BY revision DESC LIMIT 1",
                x => (x.GetInt32(0), x.GetString(1), x.GetString(2)), ("$s", source), ("$e", externalId)).Select(x => ((int, string, string)?)x).FirstOrDefault();
        }
        if (previous is { } same && same.ContentHash == contentHash)
            return new("unchanged", same.NotePath, same.Revision, null);

        var revision = (previous?.Revision ?? 0) + 1;
        var occurred = DateTime.TryParse(r.Timestamp, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : (DateTime?)null;
        var day = (occurred ?? DateTime.UtcNow).ToString("yyyy-MM-dd");
        var title = string.IsNullOrWhiteSpace(r.Title) ? FirstLine(r.Content) : r.Title!.Trim();
        var name = $"{day} {NoteBuilder.SafeFileName(title, 70)} ({NoteBuilder.SafeFileName(externalId, 40)})" + (revision > 1 ? $" rev {revision}" : "");
        var rel = $"{Knowledge}/Evidence/External/{NoteBuilder.SafeFileName(source, 40)}/{name}.md";
        for (var n = 2; File.Exists(vault.Resolve(rel)); n++) rel = $"{Knowledge}/Evidence/External/{NoteBuilder.SafeFileName(source, 40)}/{name} ({n}).md";

        var body = Note(r, source, externalId, revision, title, occurred, key, previous?.NotePath);
        var w = writer.WriteGeneratedNote(rel, body, $"external record {source}:{externalId} rev {revision}", null);
        if (w.Outcome is not ("created" or "dry-run"))
            return new("failed", rel, revision, null, w.Reason);
        using (var c = store.Db.Open())
            Db.Exec(c, """
                INSERT INTO external_records(source,external_id,idempotency_key,content_hash,revision,note_path,occurred_at,received_at)
                VALUES($s,$e,$k,$h,$r,$p,$o,$now)
                """, ("$s", source), ("$e", externalId), ("$k", key), ("$h", contentHash), ("$r", revision), ("$p", rel),
                ("$o", occurred?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")), ("$now", Db.Now()));
        store.Audit("external.received", key, new { source, externalId, revision, note = rel });
        if (w.Outcome == "dry-run") return new("planned", rel, revision, null);

        // The same pipeline as every other note: dedup, chunking and indexing; extraction follows when it is turned on.
        var ingest = await pipeline.IngestFileAsync(vault.Resolve(rel), ct);
        using (var c = store.Db.Open())
            Db.Exec(c, "UPDATE external_records SET source_identity=$i WHERE idempotency_key=$k", ("$i", ingest.Identity), ("$k", key));
        store.Enqueue("index", "index", new { });
        if (options.Knowledge.ExtractionEnabled && options.Knowledge.ExtractDocuments)
            store.Enqueue("knowledge.extract-sources", "knowledge:extract-sources", new { }, TimeSpan.FromSeconds(30));
        return new(revision > 1 ? "revised" : "created", rel, revision, ingest.Identity);
    }

    private string Note(ExternalRecord r, string source, string externalId, int revision, string title, DateTime? occurred, string key, string? previousNote)
    {
        var nb = new NoteBuilder()
            .Front("type", "external-record")
            .Front("mindora_id", KeyFor(source, externalId, revision))
            .Front("mindora_kind", "external-record")
            .Front("source", source)
            .Front("external_id", externalId)
            .Front("revision", revision)
            .Front("occurred_at", occurred?.ToString("yyyy-MM-ddTHH:mm:ssZ") ?? "")
            .Front("received_at", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            .Front("original_url", r.Url ?? "")
            .Front("idempotency_key", key)
            .Front("previous_revision", previousNote is null ? "" : $"[[{previousNote[..^3]}]]")
            .Front("verification", "unverified")
            .Front("tags", new[] { "mindora/external", "mindora/external/" + source })
            .H1(title);
        // Kept short: the callout is indexed with the content, and a long one was quoted in answers (rehearsal of 2026-12-07).
        // The link to the previous revision is in the frontmatter (an Obsidian property link).
        nb.Callout("info", $"From {source}" + (revision > 1 ? $", revision {revision}" : ""), "Kept as received; unverified.");
        nb.H2("Content");
        nb.Raw(r.Content.Replace("\r\n", "\n").Trim());
        var meta = new List<string>();
        if (r.Url is { Length: > 0 }) meta.Add($"**original**: {r.Url}");
        if (occurred is not null) meta.Add($"**date**: {occurred:yyyy-MM-dd HH:mm} UTC");
        foreach (var (k, v) in (r.Metadata ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            meta.Add($"**{k}**: {MetaValue(v)}");
        if (meta.Count > 0) { nb.H2("Metadata"); nb.Bullets(meta); }
        if (r.Attachments is { Count: > 0 } atts)
        {
            nb.H2("Attachments");
            nb.Bullets(atts.Select(a => $"{a.Name ?? "attachment"}" + (a.ContentType is null ? "" : $" ({a.ContentType})") +
                (a.Url is { Length: > 0 } u ? $": {u}" : a.Reference is { Length: > 0 } rf ? $": {rf}" : "")));
        }
        return nb.Build();
    }

    /// <summary>A metadata value on one line: text as it is, a list joined with commas, anything else as compact JSON.</summary>
    public static string MetaValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => (v.GetString() ?? "").Replace("\r", " ").Replace("\n", " "),
        JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(MetaValue)),
        _ => JsonSerializer.Serialize(v)
    };

    private static string FirstLine(string content)
    {
        var line = content.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Record";
        return line.Length <= 80 ? line : line[..80];
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$")] private static partial Regex SourceName();
}
