using Mindora.Core.Publishing;
using Mindora.Core.Text;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Publishing;

namespace Mindora.Tests.Integration;

public class VaultWriterTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private static string Gen(string id, string body) => $"---\nmindora_id: \"{id}\"\n---\n# T\n{body}\n";

    [Fact]
    public void Creates_and_updates_generated_notes_only_inside_knowledge_folder()
    {
        var w = _env.Get<VaultWriter>();
        var r1 = w.WriteGeneratedNote("Knowledge/Learning/A.md", Gen("x", "one"), "test", null);
        Assert.Equal("created", r1.Outcome);
        var r2 = w.WriteGeneratedNote("Knowledge/Learning/A.md", Gen("x", "two"), "test", Fingerprints.Sha256(Gen("x", "one")));
        Assert.Equal("updated", r2.Outcome);
        Assert.Equal("refused", w.WriteGeneratedNote("Projects/A/README.md", Gen("x", "z"), "test", null).Outcome);
        Assert.Throws<UnauthorizedAccessException>(() => w.WriteGeneratedNote("Knowledge/../../escape.md", Gen("x", "z"), "test", null));
        Assert.Single(w.Revisions("Knowledge/Learning/A.md")); // original kept before update
    }

    [Fact]
    public void Never_overwrites_a_user_owned_note_at_the_same_path()
    {
        var path = _env.WriteNote("Knowledge/Learning/Mine.md", "# My own note\nhand written");
        var r = _env.Get<VaultWriter>().WriteGeneratedNote("Knowledge/Learning/Mine.md", Gen("x", "generated"), "test", null);
        Assert.Equal("refused", r.Outcome);
        Assert.Equal("# My own note\nhand written", File.ReadAllText(path));
    }

    [Fact]
    public void User_edits_to_generated_notes_turn_updates_into_proposals()
    {
        var w = _env.Get<VaultWriter>();
        w.WriteGeneratedNote("Knowledge/Technical/T.md", Gen("x", "v1"), "test", null);
        var published = Fingerprints.Sha256(Gen("x", "v1"));
        var full = Path.Combine(_env.Vault, "Knowledge", "Technical", "T.md");
        File.WriteAllText(full, Gen("x", "v1 plus my edit"));
        var r = w.WriteGeneratedNote("Knowledge/Technical/T.md", Gen("x", "v2"), "test", published);
        Assert.Equal("proposed", r.Outcome);
        Assert.Contains("my edit", File.ReadAllText(full));
    }

    [Fact]
    public void Proposal_approve_applies_with_revision_and_reject_leaves_target_unchanged()
    {
        var path = _env.WriteNote("Projects/A/README.md", "# A\noriginal text");
        var w = _env.Get<VaultWriter>();
        var r = w.RequestChange("Projects/A/README.md", "# A\nrefined text", "Refine wording", "- evidence", ChangeRisk.Substantial, "refinement");
        Assert.Equal("proposed", r.Outcome);
        Assert.Equal("# A\noriginal text", File.ReadAllText(path));
        var p = w.GetProposal(r.ProposalId!.Value)!;
        Assert.True(File.Exists(Path.Combine(_env.Vault, p.ProposalNotePath!.Replace('/', '\\'))));
        // idempotent: same proposal twice yields same id
        Assert.Equal(r.ProposalId, w.RequestChange("Projects/A/README.md", "# A\nrefined text", "Refine wording", "- evidence", ChangeRisk.Substantial, "refinement").ProposalId);

        var applied = w.Approve(p.Id, "tester");
        Assert.Equal("updated", applied.Outcome);
        Assert.Equal("# A\nrefined text", File.ReadAllText(path));
        var rev = Assert.Single(w.Revisions("Projects/A/README.md"));
        Assert.Equal("updated", w.RestoreRevision(rev.Id).Outcome);
        Assert.Equal("# A\noriginal text", File.ReadAllText(path));

        var r2 = w.RequestChange("Projects/A/README.md", "# A\nother", "x", "e", ChangeRisk.Substantial, "refinement");
        w.Reject(r2.ProposalId!.Value, "tester");
        Assert.Equal("# A\noriginal text", File.ReadAllText(path));
    }

    [Fact]
    public void Stale_proposal_is_refused_when_note_changed_after_proposal()
    {
        var path = _env.WriteNote("Projects/A/README.md", "# A\noriginal");
        var w = _env.Get<VaultWriter>();
        var r = w.RequestChange("Projects/A/README.md", "# A\nproposed", "x", "e", ChangeRisk.Substantial, "refinement");
        File.WriteAllText(path, "# A\nuser edited meanwhile");
        var a = w.Approve(r.ProposalId!.Value, "tester");
        Assert.Equal("refused", a.Outcome);
        Assert.Equal("# A\nuser edited meanwhile", File.ReadAllText(path));
    }

    [Fact]
    public void Cv_changes_always_go_to_proposals()
    {
        var path = _env.WriteNote("Christopher CV.md", "# CV\nProject Manager");
        var r = _env.Get<VaultWriter>().RequestChange("Christopher CV.md", "# CV\nSenior Project Manager", "Promote title", "none", ChangeRisk.Safe, "refinement");
        Assert.Equal("proposed", r.Outcome);
        Assert.Equal("# CV\nProject Manager", File.ReadAllText(path));
    }
}

public class NoteRefinerTests : IDisposable
{
    private readonly TestEnv _env;
    public NoteRefinerTests() => _env = new TestEnv(c => c["Mindora:Publishing:AutoApplySafeRefinements"] = "true");
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Safe_evidence_backed_link_repair_is_applied_to_project_note_with_history()
    {
        var readme = _env.WriteNote("Projects/Jarvis/README.md", "# Jarvis\nSee [[media library]] and [[Missing Note]].\n");
        _env.WriteNote("Projects/Jarvis/Media-Library.md", "# Media Library\nList of media sources for the home assistant voice control.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var r = _env.Get<NoteRefiner>().Run();
        Assert.Equal(1, r.LinkFixes);
        Assert.Equal(1, r.AutoApplied);
        var text = File.ReadAllText(readme);
        Assert.Contains("[[Media-Library]]", text);
        Assert.Contains("[[Missing Note]]", text); // ambiguous/unknown links untouched
        Assert.Single(_env.Get<VaultWriter>().Revisions("Projects/Jarvis/README.md"));
        // Running again is idempotent
        Assert.Equal(0, _env.Get<NoteRefiner>().Run().LinkFixes);
    }

    [Fact]
    public async Task Conflict_notices_are_proposed_and_original_wording_is_preserved()
    {
        _env.WriteNote("Projects/R/Release.md", "# Release\nThe Mindora release version is 1.4 and it ships on 2026-12-01 to the personal machine after tests pass.");
        _env.WriteNote("Projects/R/Release v2.md", "# Release\nThe Mindora release version is 1.5 and it ships on 2026-12-20 to the personal machine after tests pass.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var r = _env.Get<NoteRefiner>().Run();
        Assert.True(r.ConflictNotices >= 1);
        Assert.True(r.Proposed >= 1);
        Assert.Contains("version is 1.4", File.ReadAllText(Path.Combine(_env.Vault, "Projects", "R", "Release.md")));
        var p = _env.Get<VaultWriter>().ListProposals().First(x => x.Kind == "conflict-notice");
        Assert.Contains("version is 1.4", p.ProposedContent); // original text kept, notice appended
        Assert.Contains("[!warning]", p.ProposedContent);
    }
}
