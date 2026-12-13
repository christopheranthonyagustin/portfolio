using System.Text;
using Microsoft.Data.Sqlite;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Publishing;

public sealed record WriteResult(string Outcome, string RelativePath, long? ProposalId, string Reason)
{
    public bool Written => Outcome is "created" or "updated";
}

public sealed record ProposalRow(long Id, string Kind, string TargetPath, string? ProposalNotePath, string BaseHash, string ProposedContent, string Summary, string Evidence, string Risk, string Status, string CreatedAt);

/// <summary>
/// The only component that writes into the vault. Enforces the publishing policy, never deletes, never overwrites
/// user content silently, keeps a revision of every file before changing it, and writes atomically.
/// </summary>
public sealed class VaultWriter(MindoraOptions options, Store store, VaultPaths vault, PublishingPolicy policy)
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Creates or updates a Mindora-generated note inside the knowledge folder.</summary>
    public WriteResult WriteGeneratedNote(string relativePath, string content, string reason, string? previousPublishedHash)
    {
        var full = vault.Resolve(relativePath);
        var rel = vault.ToRelative(full);
        var knowledge = options.Publishing.KnowledgeFolder.Replace('\\', '/').Trim('/') + "/";
        if (!rel.StartsWith(knowledge, StringComparison.OrdinalIgnoreCase))
            return Refused(rel, $"Generated notes may only be written under '{knowledge}'.");

        if (File.Exists(full))
        {
            var current = File.ReadAllText(full);
            var parsed = ObsidianParser.Parse(current);
            if (parsed.MindoraId is null)
                return Refused(rel, "A user-owned note already exists at this path; it is never overwritten.");
            var currentHash = Fingerprints.Sha256(current);
            if (currentHash == Fingerprints.Sha256(content)) return new("unchanged", rel, null, "Content identical; nothing written.");
            var userEdited = previousPublishedHash is not null && currentHash != previousPublishedHash;
            var decision = policy.Decide(rel, isMindoraGenerated: true, ChangeRisk.Safe, userEdited);
            if (decision.Mode == PublishMode.ProposeForApproval)
            {
                var pid = Propose("generated-note-update", rel, current, content, "Update of a Mindora note that you edited", reason, ChangeRisk.Substantial);
                return new("proposed", rel, pid, decision.Reason);
            }
            if (!options.Publishing.Enabled) return DryRun(rel, reason);
            SaveRevision(rel, current, "before update: " + reason, null);
            if (!WriteIfUnchanged(full, currentHash, content))
            {
                var pid = Propose("generated-note-update", rel, File.ReadAllText(full), content, "Update of a Mindora note that changed while Mindora was writing", reason, ChangeRisk.Substantial);
                return new("proposed", rel, pid, "The note was edited at the same moment; nothing was overwritten, the update is proposed instead.");
            }
            store.Audit("publish.update", rel, new { reason });
            return new("updated", rel, null, decision.Reason);
        }

        if (!options.Publishing.Enabled) return DryRun(rel, reason);
        AtomicWrite(full, content);
        store.Audit("publish.create", rel, new { reason });
        return new("created", rel, null, "New Mindora-generated note.");
    }

    /// <summary>Requests a change to an existing vault note. Applied automatically only when policy allows; otherwise a proposal is created.</summary>
    public WriteResult RequestChange(string relativePath, string newContent, string summary, string evidence, ChangeRisk risk, string kind)
    {
        var full = vault.Resolve(relativePath);
        var rel = vault.ToRelative(full);
        if (!File.Exists(full)) return Refused(rel, "Target note does not exist.");
        var current = File.ReadAllText(full);
        if (current == newContent) return new("unchanged", rel, null, "No change.");
        var isGenerated = ObsidianParser.Parse(current).MindoraId is not null;
        var decision = policy.Decide(rel, isGenerated, risk);
        switch (decision.Mode)
        {
            case PublishMode.Refuse:
                return Refused(rel, decision.Reason);
            case PublishMode.AutoWrite when options.Publishing.Enabled:
                SaveRevision(rel, current, $"before {kind}: {summary}", null);
                if (!WriteIfUnchanged(full, Fingerprints.Sha256(current), newContent))
                {
                    var cid = Propose(kind, rel, File.ReadAllText(full), newContent, summary, evidence, risk);
                    return new("proposed", rel, cid, "The note was edited at the same moment; nothing was overwritten, the change is proposed instead.");
                }
                store.Audit("refine.auto_applied", rel, new { kind, summary, evidence, risk = risk.ToString(), decision.Reason });
                return new("updated", rel, null, decision.Reason);
            case PublishMode.AutoWrite:
                return DryRun(rel, summary);
            default:
                var pid = Propose(kind, rel, current, newContent, summary, evidence, risk);
                return new("proposed", rel, pid, decision.Reason);
        }
    }

    /// <summary>Creates (idempotently) a pending proposal and its Markdown review note.</summary>
    public long Propose(string kind, string rel, string currentContent, string proposedContent, string summary, string evidence, ChangeRisk risk)
    {
        var baseHash = Fingerprints.Sha256(currentContent);
        var key = Fingerprints.Sha256(kind + "|" + rel + "|" + baseHash + "|" + Fingerprints.Sha256(proposedContent));
        using var c = store.Db.Open();
        var existing = Db.Scalar<long?>(c, "SELECT id FROM proposals WHERE dedupe_key=$k", ("$k", key));
        if (existing is not null) return existing.Value;
        // A newer proposal for the same target supersedes older pending ones of the same kind.
        Db.Exec(c, "UPDATE proposals SET status='stale', decided_at=$now, decided_by='system' WHERE target_path=$t AND kind=$k AND status='pending'",
            ("$t", rel), ("$k", kind), ("$now", Db.Now()));
        var id = Db.Scalar<long>(c, """
            INSERT INTO proposals(kind,target_path,base_hash,proposed_content,summary,evidence,risk,status,dedupe_key,created_at)
            VALUES($k,$t,$b,$p,$s,$e,$r,'pending',$d,$now) RETURNING id
            """, ("$k", kind), ("$t", rel), ("$b", baseHash), ("$p", proposedContent), ("$s", summary), ("$e", evidence), ("$r", risk.ToString()), ("$d", key), ("$now", Db.Now()));
        var notePath = WriteProposalNote(id, kind, rel, currentContent, proposedContent, summary, evidence, risk);
        Db.Exec(c, "UPDATE proposals SET proposal_note_path=$n WHERE id=$id", ("$n", notePath), ("$id", id));
        Store.Audit(c, "proposal.created", rel, new { id, kind, summary, risk = risk.ToString() });
        return id;
    }

    private string? WriteProposalNote(long id, string kind, string rel, string current, string proposed, string summary, string evidence, ChangeRisk risk)
    {
        if (!options.Publishing.Enabled) return null;
        var noteRel = options.Publishing.ProposalsFolder.Replace('\\', '/').Trim('/') + $"/Proposal {id:D4} - {NoteBuilder.SafeFileName(Path.GetFileNameWithoutExtension(rel), 60)}.md";
        var nb = new NoteBuilder()
            .Front("mindora_id", $"proposal-{id}").Front("mindora_kind", "proposal").Front("proposal_id", id).Front("status", "pending")
            .Front("target", rel).Front("risk", risk.ToString()).Front("tags", new[] { "mindora/proposal" })
            .H1($"Proposal {id}: {summary}")
            .Para($"Target: [[{rel.Replace(".md", "")}]]  \nKind: {kind} · Risk: **{risk}**")
            .Callout("info", "How to decide", $"Approve: `mindora approve {id}`\nReject: `mindora reject {id}`\nNothing changes in the target note until you approve. The current version is saved in Mindora's revision history before any change.")
            .H2("Evidence").Para(evidence)
            .H2("Changes").Raw("```diff\n" + SimpleDiff(current, proposed) + "\n```");
        var full = vault.Resolve(noteRel);
        AtomicWrite(full, nb.Build());
        return noteRel;
    }

    public ProposalRow? GetProposal(long id)
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT id,kind,target_path,proposal_note_path,base_hash,proposed_content,summary,evidence,risk,status,created_at FROM proposals WHERE id=$id", MapProposal, ("$id", id)).FirstOrDefault();
    }

    public List<ProposalRow> ListProposals(string? status = "pending")
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT id,kind,target_path,proposal_note_path,base_hash,proposed_content,summary,evidence,risk,status,created_at FROM proposals WHERE ($s IS NULL OR status=$s) ORDER BY id", MapProposal, ("$s", status));
    }

    private static ProposalRow MapProposal(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10));

    /// <summary>Applies an approved proposal. Refuses if the target changed since the proposal was made (stale).</summary>
    public WriteResult Approve(long id, string approvedBy)
    {
        var p = GetProposal(id) ?? throw new InvalidOperationException($"Proposal {id} not found.");
        if (p.Status != "pending") return new("refused", p.TargetPath, id, $"Proposal is {p.Status}, not pending.");
        var full = vault.Resolve(p.TargetPath);
        if (!File.Exists(full)) return new("refused", p.TargetPath, id, "Target note no longer exists.");
        var current = File.ReadAllText(full);
        using var c = store.Db.Open();
        if (Fingerprints.Sha256(current) != p.BaseHash)
        {
            Db.Exec(c, "UPDATE proposals SET status='stale', decided_at=$now, decided_by=$by WHERE id=$id", ("$now", Db.Now()), ("$by", approvedBy), ("$id", id));
            Store.Audit(c, "proposal.stale", p.TargetPath, new { id });
            return new("refused", p.TargetPath, id, "The note changed after this proposal was created; proposal marked stale. Re-run refinement to get a fresh proposal.");
        }
        SaveRevision(p.TargetPath, current, "before approved proposal " + id, id);
        if (!WriteIfUnchanged(full, p.BaseHash, p.ProposedContent))
            return new("refused", p.TargetPath, id, "The note changed while the proposal was being applied; nothing was written. Approve again after reviewing.");
        Db.Exec(c, "UPDATE proposals SET status='applied', decided_at=$now, decided_by=$by WHERE id=$id", ("$now", Db.Now()), ("$by", approvedBy), ("$id", id));
        Store.Audit(c, "proposal.applied", p.TargetPath, new { id, approvedBy });
        UpdateProposalNoteStatus(p, "applied");
        return new("updated", p.TargetPath, id, "Approved and applied; previous version saved in revision history.");
    }

    public WriteResult Reject(long id, string rejectedBy)
    {
        var p = GetProposal(id) ?? throw new InvalidOperationException($"Proposal {id} not found.");
        if (p.Status != "pending") return new("refused", p.TargetPath, id, $"Proposal is {p.Status}, not pending.");
        using var c = store.Db.Open();
        Db.Exec(c, "UPDATE proposals SET status='rejected', decided_at=$now, decided_by=$by WHERE id=$id", ("$now", Db.Now()), ("$by", rejectedBy), ("$id", id));
        Store.Audit(c, "proposal.rejected", p.TargetPath, new { id, rejectedBy });
        UpdateProposalNoteStatus(p, "rejected");
        return new("rejected", p.TargetPath, id, "Rejected; target unchanged.");
    }

    private void UpdateProposalNoteStatus(ProposalRow p, string status)
    {
        if (p.ProposalNotePath is null) return;
        var full = vault.Resolve(p.ProposalNotePath);
        if (!File.Exists(full)) return;
        var text = File.ReadAllText(full).Replace("status: \"pending\"", $"status: \"{status}\"");
        AtomicWrite(full, text);
    }

    /// <summary>Restores a note to a saved revision (itself saving the current content first).</summary>
    public WriteResult RestoreRevision(long revisionId)
    {
        using var c = store.Db.Open();
        var rev = Db.Query(c, "SELECT path, content FROM note_revisions WHERE id=$id", r => (r.GetString(0), r.GetString(1)), ("$id", revisionId)).FirstOrDefault();
        if (rev == default) throw new InvalidOperationException($"Revision {revisionId} not found.");
        var full = vault.Resolve(rev.Item1);
        if (File.Exists(full)) SaveRevision(rev.Item1, File.ReadAllText(full), $"before restore of revision {revisionId}", null);
        AtomicWrite(full, rev.Item2);
        Store.Audit(c, "revision.restored", rev.Item1, new { revisionId });
        return new("updated", rev.Item1, null, "Restored.");
    }

    public List<(long Id, string Path, string Reason, string CreatedAt)> Revisions(string? rel = null)
    {
        using var c = store.Db.Open();
        return Db.Query(c, "SELECT id,path,reason,created_at FROM note_revisions WHERE ($p IS NULL OR path=$p) ORDER BY id DESC LIMIT 200",
            r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)), ("$p", rel));
    }

    private void SaveRevision(string rel, string content, string reason, long? proposalId)
    {
        using var c = store.Db.Open();
        Db.Exec(c, "INSERT INTO note_revisions(path,content,content_hash,reason,proposal_id,created_at) VALUES($p,$c,$h,$r,$pid,$now)",
            ("$p", rel), ("$c", content), ("$h", Fingerprints.Sha256(content)), ("$r", reason), ("$pid", proposalId), ("$now", Db.Now()));
    }

    /// <summary>Test hook: runs between Mindora's last read of a note and its write (simulates a concurrent manual edit).</summary>
    public Action<string>? BeforeWriteHook { get; set; }

    /// <summary>
    /// Compare-and-swap write: the note is re-read right before writing and is replaced only when it still has the
    /// content Mindora based its change on. A manual edit made in the meantime is never overwritten.
    /// </summary>
    private bool WriteIfUnchanged(string fullPath, string expectedHash, string content)
    {
        BeforeWriteHook?.Invoke(fullPath);
        if (File.Exists(fullPath) && Fingerprints.Sha256(File.ReadAllText(fullPath)) != expectedHash)
        {
            store.Audit("publish.concurrent_edit", vault.ToRelative(fullPath), new { expected = expectedHash });
            return false;
        }
        AtomicWrite(fullPath, content);
        return true;
    }

    /// <summary>
    /// Write to a temp file in the same directory, then replace: a crash never leaves a half-written note.
    /// Obsidian, Windows Search or an antivirus scanner may hold the note open for a moment right after a change
    /// ("Unable to remove the file to be replaced"), so the replace is retried for a few seconds. If the note stays
    /// locked, the original is left exactly as it was, Mindora's temp file is removed and the error is raised.
    /// </summary>
    public static void AtomicWrite(string fullPath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tmp = fullPath + ".mindora-tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(fullPath)) File.Replace(tmp, fullPath, null, ignoreMetadataErrors: true);
                else File.Move(tmp, fullPath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
            {
                Thread.Sleep(Math.Min(100 * (1 << (attempt - 1)), 1600));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
                throw new IOException($"'{fullPath}' stayed locked by another program for {ReplaceAttempts} attempts; the note was left unchanged. {ex.Message}", ex);
            }
        }
    }

    /// <summary>About 6 seconds in total (0.1, 0.2, 0.4, 0.8, 1.6, 1.6, 1.6 s between attempts).</summary>
    private const int ReplaceAttempts = 8;

    private WriteResult Refused(string rel, string reason)
    {
        store.Audit("publish.refused", rel, new { reason });
        return new("refused", rel, null, reason);
    }

    private WriteResult DryRun(string rel, string reason)
    {
        store.Audit("publish.dry_run", rel, new { reason });
        return new("dry-run", rel, null, "Publishing disabled (dry run): " + reason);
    }

    /// <summary>Line diff (LCS) for proposal review notes.</summary>
    public static string SimpleDiff(string a, string b)
    {
        var x = a.Replace("\r\n", "\n").Split('\n');
        var y = b.Replace("\r\n", "\n").Split('\n');
        if ((long)x.Length * y.Length > 4_000_000) return "(file too large for inline diff)\n- " + x.Length + " lines\n+ " + y.Length + " lines";
        var dp = new int[x.Length + 1, y.Length + 1];
        for (var i = x.Length - 1; i >= 0; i--)
            for (var j = y.Length - 1; j >= 0; j--)
                dp[i, j] = x[i] == y[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var sb = new StringBuilder();
        int p = 0, q = 0, ctx = 0;
        while (p < x.Length || q < y.Length)
        {
            if (p < x.Length && q < y.Length && x[p] == y[q])
            {
                if (ctx++ < 2 || (p + 1 < x.Length && q + 1 < y.Length && x[p + 1] != y[q + 1])) sb.Append("  ").Append(x[p]).Append('\n');
                p++; q++;
            }
            else if (q < y.Length && (p >= x.Length || dp[p, q + 1] >= dp[p + 1, q])) { sb.Append("+ ").Append(y[q++]).Append('\n'); ctx = 0; }
            else { sb.Append("- ").Append(x[p++]).Append('\n'); ctx = 0; }
        }
        return sb.ToString().TrimEnd().Replace("```", "ˋˋˋ");
    }
}
