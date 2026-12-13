using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mindora.Core.Conversations;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Conversations;

public sealed record ConversationPublishResult(string Outcome, string? NotePath, ArtifactKind Kind, string Reason, int TurnsIndexed, TranscriptResult? Transcript = null);

/// <summary>
/// Normalizes a settled conversation: indexes its turns for retrieval (with conversation provenance), classifies it,
/// deduplicates against existing knowledge artifacts and publishes one Markdown note per useful conversation.
/// Learning is recorded as learning, never as demonstrated skill or achievement.
/// </summary>
public sealed partial class ConversationPublisher(Store store, CaptureService captures, VaultWriter writer, VaultPaths vault, MindoraOptions options, GeneratedNotes notes, ProjectRecords projects, TranscriptPublisher transcripts)
{
    private readonly IChunkingStrategy _chunker = ChunkingStrategies.Create(options.Ingestion.Chunking with { OverlapChars = 0 });

    public ConversationPublishResult Publish(string provider, string conversationId)
    {
        // Every conversation keeps a full evidence transcript, whatever the classification below decides.
        var transcript = transcripts.Publish(provider, conversationId);
        return PublishClassified(provider, conversationId) with { Transcript = transcript };
    }

    private ConversationPublishResult PublishClassified(string provider, string conversationId)
    {
        var turns = captures.CurrentTurns(provider, conversationId);
        if (turns.Count == 0) return new("skipped", null, ArtifactKind.NotUseful, "No complete turns captured.", 0);
        var indexed = IndexTurns(provider, conversationId, turns);

        var known = KnownProjects();
        var cls = ConversationClassifier.Classify(turns.Select(t => (t.Role, t.Text)).ToList(), known);
        using (var c = store.Db.Open())
            Db.Exec(c, "UPDATE conversations SET classification=$k WHERE provider=$p AND conversation_id=$c", ("$k", cls.Kind.ToString()), ("$p", provider), ("$c", conversationId));
        if (cls.Kind == ArtifactKind.NotUseful)
        {
            SetConversationStatus(provider, conversationId, "not-useful");
            store.Audit("conversation.not_published", $"{provider}:{conversationId}", new { cls.Reason });
            return new("skipped", null, cls.Kind, cls.Reason, indexed);
        }
        if (!options.Publishing.ClassifiedConversationNotes)
        {
            store.Audit("conversation.not_published", $"{provider}:{conversationId}", new { reason = "classified conversation notes are off; the transcript is the evidence" });
            return new("transcript-only", null, cls.Kind, "Classified conversation notes are off (Publishing.ClassifiedConversationNotes); only the evidence transcript is written.", indexed);
        }

        var canonicalKey = $"conversation:{provider}:{conversationId}";
        var title = TitleFor(turns);
        var body = BuildNote(provider, conversationId, turns, cls, title, canonicalKey);
        var fingerprint = Fingerprints.ContentFingerprint(StripFrontmatter(body));

        // Deduplicate against other knowledge artifacts: a near-identical artifact gets this conversation as an extra source.
        var existing = store.GetArtifactByKey(canonicalKey);
        if (existing is null)
        {
            var similar = FindSimilarArtifact(body, canonicalKey);
            if (similar is not null)
            {
                store.AddArtifactSource(similar.Value.Id, canonicalKey, "duplicate-conversation");
                SetConversationStatus(provider, conversationId, "linked");
                store.Audit("conversation.linked", canonicalKey, new { artifact = similar.Value.Path, similarity = similar.Value.Similarity });
                return new("linked", similar.Value.Path, cls.Kind, $"Near-duplicate of existing artifact '{similar.Value.Path}' ({similar.Value.Similarity:P0}); linked as an additional source instead of creating a new note.", indexed);
            }
        }
        // A recorded artifact counts only if its note is really in the vault (wherever the user moved it). It may have been
        // recorded while publishing was off (dry run), before the knowledge folder was moved, or the user deleted the note.
        if (notes.IsUpToDate(canonicalKey, fingerprint))
        {
            SetConversationStatus(provider, conversationId, "published");
            return new("unchanged", store.GetArtifactByKey(canonicalKey)!.NotePath, cls.Kind, "Conversation re-captured without new content; no duplicate artifact created.", indexed);
        }

        var folder = options.Publishing.KnowledgeFolder.TrimEnd('/') + "/" + ConversationClassifier.FolderFor(cls.Kind, cls.Project);
        var gate = Core.Quality.NoteQuality.ValidateGenerated(body, KindLabel(cls.Kind));
        if (!gate.Ok)
        {
            var nr = notes.RecordNeedsReview(canonicalKey, cls.Kind.ToString(), title, UniquePath(folder, title, canonicalKey), fingerprint, gate, [(canonicalKey, "conversation")]);
            SetConversationStatus(provider, conversationId, "needs-review");
            return new(nr.Outcome, nr.RelativePath, cls.Kind, nr.Reason, indexed);
        }
        var (result, relPath) = notes.Publish(canonicalKey, cls.Kind.ToString(), title, UniquePath(folder, title, canonicalKey), body, fingerprint,
            $"conversation {provider}:{conversationId} ({cls.Kind})", [(canonicalKey, "conversation")]);
        if (result.Outcome is "created" or "updated" or "unchanged" or "dry-run")
        {
            SetConversationStatus(provider, conversationId, result.Outcome == "dry-run" ? "dry-run" : "published");
            if (cls.Kind == ArtifactKind.LearningRecord) AppendLearningHistory(title, relPath, cls, turns);
        }
        else if (result.Outcome == "skipped") SetConversationStatus(provider, conversationId, "note-deleted");
        return new(result.Outcome, relPath, cls.Kind, result.Reason, indexed);
    }

    private int IndexTurns(string provider, string conversationId, List<CaptureService.TurnRow> turns)
    {
        var n = 0;
        foreach (var t in turns)
        {
            var identity = $"conv:{provider}:{conversationId}:{t.Index}:{t.Role}".ToLowerInvariant();
            var hash = Fingerprints.Sha256(t.Text);
            var existing = store.GetSourceByIdentity(identity);
            if (existing is not null && existing.ContentHash == hash) continue;
            var title = (t.Title ?? $"{provider} conversation") + $" — {(t.Role == "user" ? "prompt" : "response")} {t.Index}";
            long id;
            if (existing is null)
            {
                id = store.InsertSource(new SourceRow
                {
                    Identity = identity, Kind = SourceKind.ConversationTurn, Uri = identity, Url = t.Url, Title = title, ContentHash = hash,
                    Fingerprint = Fingerprints.ContentFingerprint(t.Text), SimHash = Fingerprints.SimHash(t.Text), SizeBytes = t.Text.Length,
                    ModifiedAt = t.CapturedAt, Status = SourceStatus.Extracted,
                    EvidenceStatus = t.Role == "assistant" ? EvidenceStatus.AiGeneratedSuggestion : EvidenceStatus.Unverified,
                    MetadataJson = JsonSerializer.Serialize(new { provider, conversationId, turn = t.Index, role = t.Role, versions = t.Version })
                });
            }
            else
            {
                id = existing.Id;
                var prev = store.GetRawText(id);
                if (prev is not null) store.AddVersion(id, existing.Version, existing.ContentHash, existing.Fingerprint, prev);
                store.UpdateSourceContent(id, hash, Fingerprints.ContentFingerprint(t.Text), Fingerprints.SimHash(t.Text), t.Text.Length, t.CapturedAt, title, existing.Version + 1, SourceStatus.Extracted, null, existing.MetadataJson);
            }
            store.SaveRawText(id, t.Text, "browser-capture");
            var drafts = IngestionPipeline.Evaluate(_chunker.ChunkMarkdown(t.Text));
            store.ReplaceChunks(id, title, drafts, d => new Provenance
            {
                SourceUri = identity, Url = t.Url, ConversationId = conversationId, Provider = provider, TurnIndex = t.Index, Timestamp = t.CapturedAt, Section = d.Section
            });
            store.SetSourceStatus(id, SourceStatus.Chunked);
            n++;
        }
        return n;
    }

    private string BuildNote(string provider, string conversationId, List<CaptureService.TurnRow> turns, Classification cls, string title, string canonicalKey)
    {
        var url = turns.Last().Url;
        var first = turns.First(t => t.Role == "user" || true);
        var dates = turns.Select(t => t.CapturedAt).OrderBy(x => x).ToList();
        var code = turns.Where(t => t.Role == "assistant").SelectMany(t => JsonSerializer.Deserialize<List<CodeBlock>>(t.CodeJson) ?? []).Where(cb => cb.Code.Trim().Length > 0)
            .DistinctBy(cb => Fingerprints.ContentFingerprint(cb.Code)).Take(12).ToList();
        var tables = turns.SelectMany(t => JsonSerializer.Deserialize<List<string>>(t.TablesJson) ?? []).Where(t => t.Any(char.IsLetterOrDigit)).Distinct().Take(6).ToList();
        var links = turns.SelectMany(t => JsonSerializer.Deserialize<List<LinkRef>>(t.LinksJson) ?? []).Where(l => l.Href.StartsWith("http")).DistinctBy(l => l.Href).Take(30).ToList();
        var atts = turns.SelectMany(t => JsonSerializer.Deserialize<List<AttachmentRef>>(t.AttachmentsJson) ?? []).DistinctBy(a => a.Name).ToList();
        var regenerated = turns.Count(t => t.Version > 1);

        var nb = new NoteBuilder()
            .Front("mindora_id", canonicalKey)
            .Front("mindora_kind", KindLabel(cls.Kind))
            .Front("source", provider)
            .Front("conversation_url", url)
            .Front("conversation_id", conversationId)
            .Front("captured", dates.First()[..10])
            .Front("updated", dates.Last()[..10])
            .Front("evidence_status", NoteBuilder.StatusLabel(EvidenceStatus.AiGeneratedSuggestion))
            .Front("project", cls.Project)
            .Front("tags", new[] { "mindora/" + KindTag(cls.Kind) }.Concat(cls.Topics.Select(t => "topic/" + Regex.Replace(t, @"[^a-z0-9]+", "-").Trim('-'))).ToList())
            .H1(title)
            .Callout("note", "Provenance", $"Captured from a {ProviderName(provider)} conversation ([open original]({url})), {turns.Count} visible turn(s), {dates.First()[..10]} – {dates.Last()[..10]}.\n" +
                     "Status: **AI-generated suggestion** — not independently verified. " + (cls.Kind == ArtifactKind.LearningRecord
                         ? "This records learning activity; it is not evidence of demonstrated skill or professional achievement."
                         : "Verify before relying on it.") +
                     (regenerated > 0 ? $"\n{regenerated} response(s) were regenerated or edited; the latest visible version is used, earlier versions are kept in Mindora." : ""));
        if (cls.Project is not null) nb.Para(projects.ProjectLine(cls.Project));

        nb.H2("Question");
        nb.Para(Quote(turns.Where(t => t.Role == "user").Select(t => t.Text).FirstOrDefault() ?? "", 1200));
        var followUps = turns.Where(t => t.Role == "user").Skip(1).Select(t => OneLine(t.Text, 160)).ToList();
        if (followUps.Count > 0) { nb.H3("Follow-up questions"); nb.Bullets(followUps); }

        var keyPoints = KeyPoints(turns.Where(t => t.Role == "assistant").Select(t => t.Text)).Take(12).ToList();
        if (keyPoints.Count > 0) { nb.H2("Key points"); nb.Bullets(keyPoints); }

        if (code.Count > 0)
        {
            nb.H2("Code");
            foreach (var cb in code) nb.Raw($"```{cb.Language ?? ""}\n{cb.Code.TrimEnd()}\n```");
        }
        if (tables.Count > 0)
        {
            nb.H2("Tables");
            foreach (var t in tables) nb.Raw(t);
        }
        if (links.Count > 0)
        {
            nb.H2("Links");
            nb.Bullets(links.Select(l => $"[{EscapeLinkText(l.Text.Length > 0 ? l.Text : l.Href)}]({l.Href})"));
        }
        if (atts.Count > 0)
        {
            nb.H2("Attachments (referenced only)");
            nb.Bullets(atts.Select(a => $"{a.Name}{(a.Kind is null ? "" : $" ({a.Kind})")} — status: ReferencedOnly (file content was not captured)"));
        }
        nb.H2("Transcript (latest visible versions)");
        foreach (var t in turns)
            nb.Raw($"**{(t.Role == "user" ? "You" : ProviderName(provider))}** · turn {t.Index}\n\n{Quote(t.Text, 4000)}");
        return nb.Build();
    }

    private static IEnumerable<string> KeyPoints(IEnumerable<string> responses)
    {
        foreach (var r in responses)
        {
            var noCode = Regex.Replace(r, "```[\\s\\S]*?```", "");
            var lines = noCode.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var headings = lines.Where(l => l.StartsWith('#')).Select(l => l.TrimStart('#', ' ')).Where(l => l.Length > 3);
            var bullets = lines.Where(l => (l.StartsWith("- ") || l.StartsWith("* ") || Regex.IsMatch(l, @"^\d+[.)]\s")) && l.Length > 15)
                .Select(l => Regex.Replace(l, @"^([-*]|\d+[.)])\s+", ""));
            var points = headings.Concat(bullets).Select(p => OneLine(p, 220)).ToList();
            if (points.Count == 0)
                points = SentenceSplit().Split(noCode).Select(s => s.Trim()).Where(s => s.Length > 40).Take(3).Select(s => OneLine(s, 220)).ToList();
            foreach (var p in points) yield return p;
        }
    }

    private static string TitleFor(List<CaptureService.TurnRow> turns)
    {
        var pageTitle = turns.Select(t => t.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && !Regex.IsMatch(t!, @"^(ChatGPT|Claude|Gemini|New chat)$", RegexOptions.IgnoreCase));
        if (pageTitle is not null) return NoteBuilder.SafeFileName(Regex.Replace(pageTitle, @"\s*[-|]\s*(ChatGPT|Claude|Gemini)\s*$", ""), 80);
        var q = turns.FirstOrDefault(t => t.Role == "user")?.Text ?? "Conversation";
        return NoteBuilder.SafeFileName(OneLine(q, 70), 70);
    }

    private string UniquePath(string folder, string title, string canonicalKey)
    {
        var rel = $"{folder}/{NoteBuilder.SafeFileName(title)}.md";
        var full = vault.Resolve(rel);
        if (!File.Exists(full)) return rel;
        var existing = Mindora.Core.Obsidian.ObsidianParser.Parse(File.ReadAllText(full));
        if (existing.MindoraId == canonicalKey) return rel;
        return $"{folder}/{NoteBuilder.SafeFileName(title, 70)} ({Fingerprints.Sha256(canonicalKey)[..6]}).md";
    }

    private void AppendLearningHistory(string title, string relPath, Classification cls, List<CaptureService.TurnRow> turns)
    {
        var historyRel = options.Publishing.KnowledgeFolder.TrimEnd('/') + "/Learning/Learning History.md";
        var full = vault.Resolve(historyRel);
        var entry = $"- {turns.First().CapturedAt[..10]} · [[{relPath[..^3]}|{title}]]{(cls.Topics.Count > 0 ? " · " + string.Join(", ", cls.Topics) : "")} · learning (AI conversation), not demonstrated skill";
        string content;
        string? prevHash = null;
        if (File.Exists(full))
        {
            var current = File.ReadAllText(full);
            if (current.Contains($"[[{relPath[..^3]}|")) return; // idempotent: one entry per artifact
            content = current.TrimEnd() + "\n" + entry + "\n";
            prevHash = Fingerprints.Sha256(current); // generated index note: treat current state as Mindora's last write
        }
        else
        {
            content = new NoteBuilder().Front("mindora_id", "learning-history").Front("mindora_kind", "learning-history")
                .Front("evidence_status", "AI-generated suggestion").Front("tags", new[] { "mindora/learning" })
                .H1("Learning History")
                .Para("Chronological record of topics explored with AI assistants. Entries record learning activity only; they are not claims of demonstrated skill or achievement.")
                .Raw(entry).Build();
        }
        writer.WriteGeneratedNote(historyRel, content, "learning history entry", prevHash);
    }

    private HashSet<string> KnownProjects()
    {
        var projects = Path.Combine(vault.Root, "Projects");
        return Directory.Exists(projects)
            ? Directory.EnumerateDirectories(projects).Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
    }

    // ---- artifacts
    private (long Id, string Path, double Similarity)? FindSimilarArtifact(string body, string excludeKey)
    {
        using var c = store.Db.Open();
        var arts = Db.Query(c, "SELECT id, note_path FROM artifacts WHERE canonical_key<>$k AND kind<>$tk", r => (r.GetInt64(0), r.GetString(1)),
            ("$k", excludeKey), ("$tk", TranscriptPublisher.ArtifactKindName));
        var sh = Fingerprints.Shingles(TranscriptOnly(body));
        foreach (var (id, path) in arts)
        {
            var full = vault.Resolve(path);
            if (!File.Exists(full)) continue;
            var sim = Fingerprints.Jaccard(sh, Fingerprints.Shingles(TranscriptOnly(File.ReadAllText(full))));
            if (sim >= options.Dedup.NearDuplicateThreshold) return (id, path, sim);
        }
        return null;
    }

    private void SetConversationStatus(string provider, string id, string status)
    {
        using var c = store.Db.Open();
        Db.Exec(c, "UPDATE conversations SET status=$s WHERE provider=$p AND conversation_id=$c", ("$s", status), ("$p", provider), ("$c", id));
    }

    private static string StripFrontmatter(string md) => Regex.Replace(md, @"\A---[\s\S]*?\n---\n", "");
    private static string TranscriptOnly(string md)
    {
        var i = md.IndexOf("## Transcript", StringComparison.Ordinal);
        return i >= 0 ? md[i..] : StripFrontmatter(md);
    }
    private static string Quote(string text, int max) => text.Length > max ? text[..max] + "\n\n*(truncated in this note; full text is kept in Mindora's capture store)*" : text;
    private static string OneLine(string s, int max) { var o = Regex.Replace(s, @"\s+", " ").Trim(); return o.Length > max ? o[..max] + "…" : o; }
    private static string EscapeLinkText(string s) => s.Replace("[", "(").Replace("]", ")");
    private static string ProviderName(string p) => p switch { "chatgpt" => "ChatGPT", "claude" => "Claude", "gemini" => "Gemini", _ => p };
    private static string KindLabel(ArtifactKind k) => k switch
    {
        ArtifactKind.LearningRecord => "learning-record", ArtifactKind.TechnicalArtifact => "technical-artifact", ArtifactKind.DecisionRecord => "decision-record",
        ArtifactKind.ProjectHistory => "project-history", ArtifactKind.Workflow => "workflow", _ => "research"
    };
    private static string KindTag(ArtifactKind k) => KindLabel(k);

    [GeneratedRegex(@"(?<=[.!?])\s+")] private static partial Regex SentenceSplit();
}
