using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Quality;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Integration;

/// <summary>Graph edges written as relative Markdown links, and the read-only coverage report (audit of 2026-12-06).</summary>
public class GraphCoverageTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Relative_markdown_links_become_graph_edges_and_external_urls_do_not()
    {
        _env.WriteNote("Projects/Atlas/README.md", "# Atlas\n\nSee the [requirements](docs/SRS%20v2.md#scope), the [design](./docs/design) and [the parent](../Overview.md). Vendor site: [carrier](https://example.test/api).");
        _env.WriteNote("Projects/Atlas/docs/SRS v2.md", "# SRS v2\n\nThe system shall send a daily summary of delayed shipments.");
        _env.WriteNote("Projects/Atlas/docs/design.md", "# Design\n\nA worker polls the carrier every fifteen minutes.");
        _env.WriteNote("Projects/Overview.md", "# Overview\n\nAll projects in one place.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);

        var store = _env.Get<Store>();
        var readme = Source(_env, Path.Combine(_env.Vault, "Projects", "Atlas", "README.md"));
        var targets = store.Rows("SELECT l.kind, l.target, s.title FROM links l LEFT JOIN sources s ON s.id=l.target_source_id WHERE l.from_source_id=" + readme.Id,
            r => (Kind: r.GetString(0), Target: r.GetString(1), Title: r.IsDBNull(2) ? null : r.GetString(2)));
        Assert.Contains(targets, t => t.Kind == "mdlink" && t.Title == "SRS v2");
        Assert.Contains(targets, t => t.Kind == "mdlink" && t.Title == "Design");
        Assert.Contains(targets, t => t.Kind == "mdlink" && t.Title == "Overview");
        Assert.Contains(targets, t => t.Kind == "url" && t.Title is null);

        var report = _env.Get<CoverageReport>().Run();
        Assert.Equal(0, report.Graph.EdgesUnresolved);
        Assert.Equal(0, report.Graph.OrphanNotes);
        Assert.Contains("no person, project, skill or concept entity nodes", report.Graph.EntityModel);
    }

    [Fact]
    public async Task The_coverage_report_counts_what_was_left_out_and_why_without_any_note_text()
    {
        _env.WriteNote("Projects/Atlas/README.md", "# Atlas\n\nSecret-ish sentence that must not appear in the report.");
        _env.WriteNote("Projects/Atlas/web/plugins/datepicker/README.md", "# Datepicker\n\nA third-party date picker.");
        File.WriteAllText(Path.Combine(_env.Vault, "Projects", "Atlas", "app.js"), "console.log(1)");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var report = _env.Get<CoverageReport>().Run();
        var md = CoverageReport.ToMarkdown(report) + CoverageReport.ToJson(report);
        Assert.DoesNotContain("Secret-ish", md);
        var notes = report.Files.Single(f => f.Category == "markdown note");
        Assert.Equal(1, notes.Excluded["third-party library docs"]);
        Assert.Equal(1, report.Files.Single(f => f.Category == "code and other").Excluded["type not ingested from the vault"]);
        Assert.Empty(report.EligibleButNotRegistered);
    }
}
