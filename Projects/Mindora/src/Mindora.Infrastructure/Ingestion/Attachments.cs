using System.Globalization;
using System.Text.RegularExpressions;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Retrieval;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Ingestion;

public sealed record AttachmentResult(string Outcome, string? FilePath, string? NotePath, string Sha256, string? OfferNotePath = null, string? Error = null, string? TextNotePath = null);

/// <summary>
/// The supported path for a file that was uploaded in a chat. The chat page never gives the extension the file's bytes,
/// so the owner (or n8n) supplies the file and names the conversation. The file is copied, byte for byte, into
/// <c>{Knowledge}/Evidence/Attachments/{provider}/</c>; the original is only read. A companion note records the
/// conversation, the transcript link and the file's SHA-256. Both go through the one ingestion pipeline. Nothing is
/// overwritten: the same file again is reused, a different file with the same name gets a new name.
/// </summary>
public sealed partial class Attachments(MindoraOptions options, Store store, VaultPaths vault, VaultWriter writer, IngestionPipeline pipeline,
    ExtractorRegistry extractors, NoteLinks links)
{
    private string Knowledge => options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/');

    /// <param name="employmentOffer">true: always write the employment offer note; null: only when the document reads as an offer letter (employer and position found); false: never.</param>
    public async Task<AttachmentResult> ImportAsync(string originalPath, string? provider, string? conversationId, bool? employmentOffer, CancellationToken ct, string? name = null, string? sourceUrl = null)
    {
        if (!File.Exists(originalPath)) return new("rejected", null, null, "", Error: "file not found: " + originalPath);
        var sha = Fingerprints.Sha256(await File.ReadAllBytesAsync(originalPath, ct));
        var prov = string.IsNullOrWhiteSpace(provider) ? "manual" : NoteBuilder.SafeFileName(provider.Trim().ToLowerInvariant(), 30);
        var folder = $"{Knowledge}/Evidence/Attachments/{prov}";
        name = NoteBuilder.SafeFileName(Path.GetFileNameWithoutExtension(name ?? Path.GetFileName(originalPath)), 120) + Path.GetExtension(name ?? originalPath).ToLowerInvariant();
        var rel = $"{folder}/{name}";
        for (var n = 2; File.Exists(vault.Resolve(rel)) && Fingerprints.Sha256(await File.ReadAllBytesAsync(vault.Resolve(rel), ct)) != sha; n++)
            rel = $"{folder}/{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
        var full = vault.Resolve(rel);
        var outcome = "reused";
        if (!File.Exists(full))
        {
            if (!options.Publishing.Enabled) return new("dry-run", rel, null, sha);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".mindora-tmp";
            File.Copy(originalPath, tmp, overwrite: true);
            if (Fingerprints.Sha256(await File.ReadAllBytesAsync(tmp, ct)) != sha) { File.Delete(tmp); return new("failed", rel, null, sha, Error: "the copy does not match the original"); }
            File.Move(tmp, full);
            outcome = "copied";
            store.Audit("attachment.copied", rel, new { original = name, sha256 = sha, provider = prov, conversationId });
        }

        var transcript = conversationId is null ? null : links.For($"conv:{prov}:{conversationId}");
        var noteRel = rel[..rel.LastIndexOf('.')] + ".md";
        var textRel = rel[..rel.LastIndexOf('.')] + " - text.md";
        var note = new NoteBuilder()
            .Front("type", "attachment")
            .Front("mindora_id", $"attachment:{prov}:{conversationId ?? "none"}:{sha[..16]}")
            .Front("mindora_kind", "attachment")
            .Front("file", $"[[{rel}]]")
            .Front("original_name", name)
            .Front("sha256", sha)
            .Front("provider", prov)
            .Front("conversation_id", conversationId ?? "")
            .Front("source_url", sourceUrl ?? "")
            .Front("transcript", transcript ?? "")
            .Front("attached_at", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            .Front("verification", "unverified")
            .Front("tags", new[] { "mindora/attachment" })
            .H1(name);
        note.Callout("info", "Attachment", "A copy of the file as supplied; the original was not changed.");
        note.Bullets(new[]
        {
            $"**File**: [[{rel}]]",
            $"**Conversation**: " + (conversationId is null ? (sourceUrl is null ? "not given" : $"not verified (source: {sourceUrl})") : $"{prov} {conversationId}" + (transcript is null ? " (no transcript note yet)" : $" {transcript}")),
            $"**SHA-256**: {sha}",
            $"**Extracted text**: [[{textRel[..^3]}]]"
        });
        // Written once: importing the same file again keeps the note as it is (its date is the first import).
        if (!File.Exists(vault.Resolve(noteRel)))
        {
            var w = writer.WriteGeneratedNote(noteRel, note.Build(), "attachment " + name, null);
            if (w.Outcome is not ("created" or "dry-run")) return new("failed", rel, noteRel, sha, Error: w.Reason);
        }

        await pipeline.IngestFileAsync(full, ct);
        await pipeline.IngestFileAsync(vault.Resolve(noteRel), ct);
        store.Enqueue("index", "index", new { });
        var text = await WriteTextNoteAsync(rel, textRel, noteRel, sha, ct);
        if (text.Error is not null) return new(outcome, rel, noteRel, sha, Error: text.Error);

        string? offerRel = null;
        if (employmentOffer != false)
        {
            var offer = await WriteOfferNoteAsync(rel, sha, prov, conversationId, transcript, employmentOffer is null, ct, sourceUrl);
            if (offer.Error is not null) return new(outcome, rel, noteRel, sha, Error: offer.Error);
            offerRel = offer.Path;
        }
        return new(outcome, rel, noteRel, sha, offerRel, TextNotePath: text.Path);
    }
    /// <summary>
    /// The file's text as a readable note next to it (page by page, tables as tables), so the owner can read in Obsidian
    /// what Mindora extracted. Written once per file; an existing note is kept. Not indexed itself (mindora_id
    /// "document:..."): the file is indexed from its own text, with page references.
    /// </summary>
    private async Task<(string? Path, string? Error)> WriteTextNoteAsync(string fileRel, string textRel, string noteRel, string sha, CancellationToken ct)
    {
        if (File.Exists(vault.Resolve(textRel))) return (textRel, null);
        var full = vault.Resolve(fileRel);
        if (extractors.For(full) is not { } ex) return (null, null);
        var r = await ex.ExtractAsync(full, ct);
        if (!r.Success) return (null, null);
        var body = ExtractedTextNote.Build(r, fileRel, noteRel, sha, DateTime.UtcNow);
        var w = writer.WriteGeneratedNote(textRel, body, "extracted text of " + Path.GetFileName(fileRel), null);
        if (w.Outcome is not ("created" or "dry-run")) return (null, w.Reason);
        if (w.Outcome != "dry-run") await pipeline.IngestFileAsync(vault.Resolve(textRel), ct);
        return (textRel, null);
    }

    private async Task<(string? Path, string? Error)> WriteOfferNoteAsync(string fileRel, string sha, string provider, string? conversationId, string? transcript, bool onlyIfOffer, CancellationToken ct, string? sourceUrl = null)
    {
        var full = vault.Resolve(fileRel);
        if (extractors.For(full) is not { } ex) return onlyIfOffer ? (null, null) : (null, "no extractor for " + Path.GetExtension(full));
        var r = await ex.ExtractAsync(full, ct);
        if (!r.Success) return onlyIfOffer ? (null, null) : (null, "extraction failed: " + r.Error);
        var o = EmploymentOffer.Parse(string.Join("\n", r.Segments.Select(s => s.Text)));
        if (onlyIfOffer && (o.Employer is null || o.Position is null)) return (null, null);   // not an offer letter
        var title = $"{o.OfferDate?.Value ?? DateTime.UtcNow.ToString("yyyy-MM-dd")} Offer - {o.Employer?.Value ?? Path.GetFileNameWithoutExtension(fileRel)}";
        var rel = $"{Knowledge}/Employment/{NoteBuilder.SafeFileName(title, 90)}.md";
        // Written once per file: an existing note for the same file is kept (the owner may have checked or edited it).
        if (File.Exists(vault.Resolve(rel)) && Mindora.Core.Obsidian.ObsidianParser.Parse(File.ReadAllText(vault.Resolve(rel))).MindoraId == $"employment-offer:{sha[..16]}")
            return (rel, null);
        var body = EmploymentOffer.Note(o, fileRel, sha, provider, conversationId, transcript, ex.Name, DateTime.UtcNow, sourceUrl);
        var w = writer.WriteGeneratedNote(rel, body, "employment offer from " + Path.GetFileName(fileRel), null);
        if (w.Outcome is not ("created" or "unchanged" or "updated" or "dry-run")) return (null, w.Reason);
        if (w.Outcome != "dry-run") await pipeline.IngestFileAsync(vault.Resolve(rel), ct);
        return (rel, null);
    }
}

public sealed record UploadResult(string Outcome, string Sha256, string? FilePath = null, string? NotePath = null, string? OfferNotePath = null, string? Error = null, string? TextNotePath = null);

/// <summary>
/// Files the owner attached to a chat, as the browser extension saw them at the moment of the drop or the file picker
/// (the chat page itself never gives the file back). The bytes are kept under <c>{Data}/attachments/{sha256}/</c> until
/// the conversation is known: a new chat has no id when the file is attached. When the extension reports the id, the
/// file goes into the vault through <see cref="Attachments.ImportAsync"/> (copy, attachment note, the one pipeline,
/// and an employment note when the file reads as an offer letter). Nothing is matched by name, title or content.
/// </summary>
public sealed partial class AttachmentInbox(MindoraOptions options, Store store, Attachments attachments)
{
    public const long MaxBytes = 25L * 1024 * 1024;
    private string Root => Path.Combine(options.DataPath, "attachments");

    public static string? Validate(string? provider, string? sha256, string? conversationId, string? name)
    {
        if (provider is not ("chatgpt" or "claude" or "gemini")) return "provider must be chatgpt, claude or gemini";
        if (sha256 is null || !Sha().IsMatch(sha256)) return "sha256 must be 64 lowercase hex characters";
        if (conversationId is not null && !SafeId().IsMatch(conversationId)) return "invalid conversation id";
        if (name is not null && (name.Length is 0 or > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return "invalid file name";
        return null;
    }

    /// <summary>Keeps the bytes (verified against their SHA-256) and, when the conversation is already known, imports them.</summary>
    public async Task<UploadResult> ReceiveAsync(string provider, string sha256, string name, string? conversationId, byte[] bytes, CancellationToken ct)
    {
        if (Validate(provider, sha256, conversationId, name) is { } error) return new("rejected", sha256, Error: error);
        if (Fingerprints.Sha256(bytes) != sha256) return new("rejected", sha256, Error: "the bytes do not match sha256");
        var dir = Path.Combine(Root, sha256);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        if (!File.Exists(path)) await File.WriteAllBytesAsync(path, bytes, ct);
        store.Audit("attachment.received", sha256, new { provider, name, bytes = bytes.Length, conversationId });
        return conversationId is null ? new("staged", sha256) : await LinkAsync(provider, sha256, conversationId, ct);
    }

    /// <summary>The conversation of a received file is now known: the file goes into the vault, linked to it.</summary>
    public async Task<UploadResult> LinkAsync(string provider, string sha256, string conversationId, CancellationToken ct)
    {
        if (Validate(provider, sha256, conversationId, null) is { } error) return new("rejected", sha256, Error: error);
        var dir = Path.Combine(Root, sha256);
        var file = Directory.Exists(dir) ? Directory.GetFiles(dir).FirstOrDefault(f => !f.EndsWith(".imported", StringComparison.Ordinal)) : null;
        if (file is null) return new("unknown", sha256, Error: "no file received with this sha256");
        var r = await attachments.ImportAsync(file, provider, conversationId, employmentOffer: null, ct);
        if (r.Error is not null) return new("failed", sha256, r.FilePath, r.NotePath, r.OfferNotePath, r.Error);
        // Kept, not deleted: a marker records that the file is in the vault.
        await File.AppendAllTextAsync(file + ".imported", $"{conversationId}\n{r.FilePath}\n", ct);
        store.Audit("attachment.linked", sha256, new { provider, conversationId, file = r.FilePath, note = r.NotePath, offer = r.OfferNotePath });
        // The chat's transcript lists the file: re-settled now (it waits if the chat is still active).
        store.Enqueue("conversation.settle", $"conv:{provider}:{conversationId}:attachment:{sha256[..16]}", new { provider, conversationId });
        return new("imported", sha256, r.FilePath, r.NotePath, r.OfferNotePath);
    }

    /// <summary>Received files whose conversation is not known yet.</summary>
    public IEnumerable<(string Sha256, string Name, DateTime Received)> Pending() =>
        !Directory.Exists(Root) ? [] : Directory.GetDirectories(Root)
            .Select(d => (Dir: d, Files: Directory.GetFiles(d)))
            .Where(x => x.Files.Length > 0 && !x.Files.Any(f => f.EndsWith(".imported", StringComparison.Ordinal)))
            .Select(x => (Path.GetFileName(x.Dir), Path.GetFileName(x.Files[0]), File.GetLastWriteTimeUtc(x.Files[0])));

    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex Sha();
    [GeneratedRegex(@"^[A-Za-z0-9_\-:.]{1,200}$")] private static partial Regex SafeId();
}
/// <summary>A field read from the document, with the exact line it came from.</summary>
public sealed record OfferField(string Value, string Quote);

public sealed record OfferFields(OfferField? Employer, OfferField? OfferDate, OfferField? Position, OfferField? BasicSalary, OfferField? EmploymentStatus,
    OfferField? Acceptance, List<string> BenefitsOnHiring, List<string> BenefitsOnRegularization, List<string> Conditions);

/// <summary>
/// Reads an employment offer letter by rules, not by a language model: labelled lines ("Position : ..."), the employer in
/// "offer of employment ... with X under", the letter date, and the benefit lists under their headings. Every value keeps
/// the line it was read from; a field the rules do not find is reported as not found, never guessed. Version "eo-1".
/// </summary>
public static partial class EmploymentOffer
{
    public const string Version = "eo-1";

    public static OfferFields Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var flat = string.Join(" ", lines);

        OfferField? Label(Regex rx) => lines.Select(l => (l, m: rx.Match(l))).Where(x => x.m.Success)
            .Select(x => new OfferField(Clean(x.m.Groups["v"].Value), x.l)).FirstOrDefault();

        OfferField? employer = null;
        if (EmployerRx().Match(flat) is { Success: true } em)
            employer = new(Clean(em.Groups["e"].Value), Sentence(flat, em.Index));

        OfferField? date = null;
        foreach (var l in lines.Take(6))
            if (DateRx().Match(l) is { Success: true } dm && DateTime.TryParse(dm.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            { date = new(d.ToString("yyyy-MM-dd"), l); break; }

        OfferField? acceptance = null;
        var ai = lines.FindIndex(l => l.Contains("Accepted by", StringComparison.OrdinalIgnoreCase));
        if (ai >= 0)
        {
            var span = string.Join(" ", lines.Skip(ai).Take(6));   // the signature block: name, line, date
            acceptance = SlashDateRx().Match(span) is { Success: true } sd
                ? new($"an \"Accepted by\" signature block with the date {sd.Value} is in the document", span)
                : new("an \"Accepted by\" line is in the document, without a date", span);
        }

        return new(employer, date,
            Label(PositionRx()), Label(SalaryRx()), Label(StatusRx()), acceptance,
            Items(lines, HiringRx(), StopHiringRx()),
            Items(lines, RegularizationRx(), StopRegularizationRx()),
            Conditions(lines));
    }

    /// <summary>The items under a heading, until a stop line: "▪" or "•" starts an item, "-" a sub-item, other lines continue the item.</summary>
    private static List<string> Items(List<string> lines, Regex heading, Regex stop)
    {
        var start = lines.FindIndex(l => heading.IsMatch(l));
        var items = new List<string>();
        if (start < 0) return items;
        foreach (var l in lines.Skip(start + 1))
        {
            if (stop.IsMatch(l)) break;
            if (l.StartsWith('▪') || l.StartsWith('•') || l.StartsWith('●')) items.Add(Clean(l[1..]));
            else if (l.StartsWith("- ") || l.StartsWith("– ")) items.Add("  - " + Clean(l[2..]));
            else if (items.Count > 0) items[^1] = items[^1] + (items[^1].EndsWith('-') ? "" : " ") + Clean(l);
            else items.Add(Clean(l));
        }
        return items;
    }

    private static List<string> Conditions(List<string> lines)
    {
        var flat = string.Join(" ", lines);
        return SubjectToRx().Matches(flat).Select(m => Sentence(flat, m.Index)).Where(s => s.Contains("offer", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
    }

    private static string Sentence(string flat, int at)
    {
        // A full stop after a single capital ("B.V.", "H.") is an abbreviation, not the end of a sentence.
        bool Abbrev(int i) => flat[i] == '.' && i >= 1 && (char.IsUpper(flat[i - 1]) && (i < 2 || flat[i - 2] is '.' or ' ')
            || Title().IsMatch(flat.AsSpan(Math.Max(0, i - 4), Math.Min(i, 4))));
        var s = flat.LastIndexOfAny(['.', ':', '*'], Math.Max(0, at - 1));
        while (s > 0 && Abbrev(s)) s = flat.LastIndexOfAny(['.', ':', '*'], s - 1);
        var e = at;
        while (true)
        {
            var dot = flat.IndexOf(". ", e, StringComparison.Ordinal);
            var colon = flat.IndexOf(": ", e, StringComparison.Ordinal);
            e = dot < 0 ? colon : colon < 0 ? dot : Math.Min(dot, colon);
            if (e < 0 || !Abbrev(e)) break;
            e++;
        }
        return flat[(s + 1)..(e < 0 ? flat.Length : e + 1)].Trim();
    }

    private static string Clean(string s) => Ordinal().Replace(s.Replace(" | ", " "), "$1$2").Trim().TrimStart(':', '|').Trim();

    public static string Note(OfferFields o, string fileRel, string sha, string provider, string? conversationId, string? transcript, string extractor, DateTime extractedAt, string? sourceUrl = null)
    {
        string V(OfferField? f) => f?.Value ?? "not found in the document";
        var nb = new NoteBuilder()
            .Front("type", "employment-offer")
            .Front("mindora_id", $"employment-offer:{sha[..16]}")
            .Front("mindora_kind", "employment-offer")
            .Front("employer", o.Employer?.Value ?? "")
            .Front("position", o.Position?.Value ?? "")
            .Front("offer_date", o.OfferDate?.Value ?? "")
            .Front("employment_status", o.EmploymentStatus?.Value ?? "")
            .Front("source_file", $"[[{fileRel}]]")
            .Front("source_sha256", sha)
            .Front("source_conversation", conversationId is null ? "" : $"{provider}:{conversationId}")
            .Front("source_url", sourceUrl ?? "")
            .Front("transcript", transcript ?? "")
            .Front("extracted_at", extractedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            .Front("extraction", $"rules {Version} on {extractor} text")
            .Front("verification", "unverified")
            .Front("tags", new[] { "mindora/employment", "mindora/employment/offer" })
            .H1($"Employment offer: {V(o.Position)} at {V(o.Employer)}");
        nb.Callout("warning", "Unverified", "Read from the document by rules; check against the original before relying on it.");
        nb.H2("Offer");
        nb.Bullets(new[]
        {
            $"**Employer**: {V(o.Employer)}",
            $"**Offer date**: {V(o.OfferDate)}",
            $"**Position**: {V(o.Position)}",
            $"**Basic salary**: {V(o.BasicSalary)}",
            $"**Employment status**: {V(o.EmploymentStatus)}",
            $"**Acceptance**: {V(o.Acceptance)}"
        });
        nb.H2("Benefits upon hiring");
        if (o.BenefitsOnHiring.Count > 0) nb.Raw(string.Join("\n", o.BenefitsOnHiring.Select(i => i.StartsWith("  - ") ? i : "- " + i))); else nb.Para("Not found in the document.");
        nb.H2("Benefits upon regularization");
        if (o.BenefitsOnRegularization.Count > 0) nb.Raw(string.Join("\n", o.BenefitsOnRegularization.Select(i => i.StartsWith("  - ") ? i : "- " + i))); else nb.Para("Not found in the document.");
        nb.H2("Conditions and disclaimers");
        if (o.Conditions.Count > 0) nb.Bullets(o.Conditions); else nb.Para("None found in the document.");
        nb.H2("Provenance");
        var quotes = new (string, OfferField?)[] { ("Employer", o.Employer), ("Offer date", o.OfferDate), ("Position", o.Position), ("Basic salary", o.BasicSalary), ("Employment status", o.EmploymentStatus), ("Acceptance", o.Acceptance) };
        nb.Bullets(new[]
        {
            $"**Source file**: [[{fileRel}]] (SHA-256 {sha})",
            $"**Source conversation**: " + (conversationId is null ? (sourceUrl is null ? "not given" : $"not verified (source: {sourceUrl})") : $"{provider} {conversationId}" + (transcript is null ? "" : $" {transcript}")),
            $"**Extraction**: rules {Version} on the {extractor} text layer, {extractedAt:yyyy-MM-dd HH:mm} UTC"
        }.Concat(quotes.Where(q => q.Item2 is not null).Select(q => $"**{q.Item1}** read from: \"{q.Item2!.Quote.Replace(" | ", " ")}\"")));
        return nb.Build();
    }

    [GeneratedRegex(@"offer of employment (?:to you )?with (?<e>.+?) (?:under|as|for|effective)\b", RegexOptions.IgnoreCase)] private static partial Regex EmployerRx();
    [GeneratedRegex(@"\b(January|February|March|April|May|June|July|August|September|October|November|December) \d{1,2}, \d{4}\b")] private static partial Regex DateRx();
    [GeneratedRegex(@"\b\d{1,2}/\d{1,2}/\d{4}\b")] private static partial Regex SlashDateRx();
    [GeneratedRegex(@"^(?:Position|Job Title|Designation)\s*\|?\s*:\s*(?<v>.+)$", RegexOptions.IgnoreCase)] private static partial Regex PositionRx();
    [GeneratedRegex(@"^(?:Basic Salary|Monthly Salary|Salary|Compensation)\s*\|?\s*:\s*(?<v>.+)$", RegexOptions.IgnoreCase)] private static partial Regex SalaryRx();
    [GeneratedRegex(@"^(?:Employment Status|Status)\s*\|?\s*:\s*(?<v>.+)$", RegexOptions.IgnoreCase)] private static partial Regex StatusRx();
    [GeneratedRegex(@"benefits upon hiring", RegexOptions.IgnoreCase)] private static partial Regex HiringRx();
    [GeneratedRegex(@"benefits upon regularization|^disclaimer\b|^\*|^sincerely|^accepted by", RegexOptions.IgnoreCase)] private static partial Regex StopHiringRx();
    [GeneratedRegex(@"benefits upon regularization", RegexOptions.IgnoreCase)] private static partial Regex RegularizationRx();
    [GeneratedRegex(@"^disclaimer\b|^\*|^sincerely|^accepted by|benefits upon hiring", RegexOptions.IgnoreCase)] private static partial Regex StopRegularizationRx();
    [GeneratedRegex(@"\bsubject to (?!tax\b)", RegexOptions.IgnoreCase)] private static partial Regex SubjectToRx();
    [GeneratedRegex(@"\b(\d+) (st|nd|rd|th)\b")] private static partial Regex Ordinal();
    [GeneratedRegex(@"(\bMr|\bMs|\bDr|Mrs|\bLtd|\bInc|Corp|\bCo|\bJr|\bSr|\bNo)$")] private static partial Regex Title();
}
