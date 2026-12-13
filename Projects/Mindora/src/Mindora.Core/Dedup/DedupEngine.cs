using Mindora.Core.Model;
using Mindora.Core.Text;

namespace Mindora.Core.Dedup;

/// <summary>What the deduplication engine needs to know about an already-registered source.</summary>
public sealed record SourceSnapshot(
    long Id,
    string Identity,
    string ContentHash,
    string Fingerprint,
    ulong SimHash,
    string Title,
    Func<string> LoadText);

/// <summary>A source about to be registered.</summary>
public sealed record DedupCandidate(string Identity, string ContentHash, string Fingerprint, string Text, string Title = "");

public interface IDedupIndex
{
    SourceSnapshot? FindByIdentity(string identity);
    IEnumerable<SourceSnapshot> FindByContentHash(string contentHash);
    IEnumerable<SourceSnapshot> FindByFingerprint(string fingerprint);
    /// <summary>Cheap pre-filter for near-duplicates (e.g. SimHash band / same title / same folder).</summary>
    IEnumerable<SourceSnapshot> NearDuplicateCandidates(ulong simHash, string title, string identity);
}

/// <summary>
/// Primary decision plus non-destructive annotations (merge proposals, conflicts). The primary action is always
/// one of Create, Skip, Link or Update; similarity never produces a destructive action (SRS 8).
/// </summary>
public sealed record DedupResult(DedupDecision Primary, IReadOnlyList<DedupDecision> Annotations)
{
    public bool ShouldProcess => Primary.Action is DedupAction.Create or DedupAction.Update;
}

/// <summary>Layered deduplication: identity → exact hash → normalized fingerprint → near-duplicate (shingles) → conflict check.</summary>
public sealed class DedupEngine(double nearDuplicateThreshold = 0.80, int simHashMaxDistance = 18)
{
    /// <summary>Minimum word-shingle overlap for two texts to be considered versions of each other when facts differ.</summary>
    public const double ConflictThreshold = 0.45;

    public DedupResult Decide(DedupCandidate c, IDedupIndex index)
    {
        // Layer 1: source identity (same path / same conversation turn / same URL).
        var existing = index.FindByIdentity(c.Identity);
        if (existing is not null)
        {
            if (existing.ContentHash == c.ContentHash)
                return new(new(DedupAction.Skip, "Unchanged: same source identity and identical content hash.", existing.Id, 1.0, "identity+hash"), []);
            if (existing.Fingerprint == c.Fingerprint)
                return new(new(DedupAction.Skip, "Formatting-only change: normalized content fingerprint is identical; not re-indexed.", existing.Id, 1.0, "identity+fingerprint"), []);

            var notes = new List<DedupDecision>();
            var prevText = existing.LoadText();
            var sim = Fingerprints.Jaccard(Fingerprints.Shingles(prevText), Fingerprints.Shingles(c.Text));
            if (LooksConflicting(prevText, c.Text))
                notes.Add(new(DedupAction.Conflict, "New version changes facts (numbers/dates/negations) relative to the previous version; both versions retained.", existing.Id, sim, "version-conflict"));
            return new(new(DedupAction.Update, $"Changed content for existing source; new version recorded (similarity to previous version {sim:P0}). Previous version retained in history.", existing.Id, sim, "identity"), notes);
        }

        // Layer 2: exact duplicate content elsewhere (renamed/copied file, repeated attachment).
        var exact = index.FindByContentHash(c.ContentHash).FirstOrDefault();
        if (exact is not null)
            return new(new(DedupAction.Link, $"Exact duplicate of '{exact.Identity}' (SHA-256 match); linked, not re-processed.", exact.Id, 1.0, "content-hash"), []);

        // Layer 3: same normalized content (formatting / whitespace / case differences only).
        var fp = index.FindByFingerprint(c.Fingerprint).FirstOrDefault();
        if (fp is not null)
            return new(new(DedupAction.Link, $"Same normalized content as '{fp.Identity}' (fingerprint match, formatting differs); linked, not re-processed.", fp.Id, 1.0, "fingerprint"), []);

        // Layer 4: near-duplicate / revised version under another identity. Never destructive.
        var annotations = new List<DedupDecision>();
        var candShingles = Fingerprints.Shingles(c.Text);
        var simHash = Fingerprints.SimHash(c.Text);
        foreach (var other in index.NearDuplicateCandidates(simHash, c.Title, c.Identity))
        {
            if (other.Identity == c.Identity) continue;
            // SimHash is only a cheap pre-filter in the index; the decision is made on exact shingle overlap.
            _ = simHashMaxDistance;
            var otherText = other.LoadText();
            // Another document from the same template (a second certificate) is neither a version of this one nor a conflict.
            if (!Subjects.Same(other.Title, otherText, c.Title, c.Text)) continue;
            var jac = Fingerprints.Jaccard(candShingles, Fingerprints.Shingles(otherText));
            // Changed values break the shingles around them, so a conflicting version is detected at a lower overlap.
            var conflicting = jac >= ConflictThreshold && LooksConflicting(otherText, c.Text);
            if (jac < nearDuplicateThreshold && !conflicting) continue;

            if (conflicting)
                annotations.Add(new(DedupAction.Conflict, $"Near-duplicate of '{other.Identity}' ({jac:P0} shingle overlap) but facts differ (numbers/dates/negation); kept separately and flagged as conflicting versions.", other.Id, jac, "near-duplicate-conflict"));
            else
            {
                var novel = NovelShare(candShingles, Fingerprints.Shingles(otherText));
                annotations.Add(new(DedupAction.MergeProposal, $"Near-duplicate of '{other.Identity}' ({jac:P0} shingle overlap, {novel:P0} new material). Merge proposed only; both sources kept.", other.Id, jac, "near-duplicate"));
            }
        }

        var reason = annotations.Count == 0
            ? "New content: no identity, hash, fingerprint or near-duplicate match."
            : $"New source registered; {annotations.Count} related record(s) flagged for review (non-destructive).";
        return new(new(DedupAction.Create, reason, null, null, "new"), annotations);
    }

    /// <summary>Semantic duplicate check from embedding similarity. Produces a proposal, never a merge (SRS 8).</summary>
    public static DedupDecision? SemanticCandidate(long otherSourceId, string otherIdentity, double cosine, double threshold) =>
        cosine >= threshold
            ? new(DedupAction.MergeProposal, $"Semantically similar to '{otherIdentity}' (cosine {cosine:F2}); candidate signal only, no merge performed.", otherSourceId, cosine, "semantic")
            : null;

    /// <summary>Two similar texts conflict when their numeric/date facts or negation polarity differ.</summary>
    public static bool LooksConflicting(string a, string b)
    {
        var fa = Fingerprints.Facts(a);
        var fb = Fingerprints.Facts(b);
        // A conflict is a *replaced* fact: each side has a value the other lacks (e.g. "v2.1" vs "v2.3").
        // Pure additions (a new paragraph with a new date) are not conflicts.
        var factsDiffer = fa.Except(fb, StringComparer.OrdinalIgnoreCase).Any() && fb.Except(fa, StringComparer.OrdinalIgnoreCase).Any();
        var negDiffer = Fingerprints.NegationCount(a) != Fingerprints.NegationCount(b);
        return factsDiffer || negDiffer;
    }

    private static double NovelShare(HashSet<ulong> cand, HashSet<ulong> other) =>
        cand.Count == 0 ? 0 : (double)cand.Count(x => !other.Contains(x)) / cand.Count;
}
