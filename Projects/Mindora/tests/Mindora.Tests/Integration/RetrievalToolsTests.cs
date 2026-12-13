using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Mindora.App;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace Mindora.Tests.Integration;

/// <summary>
/// NLR 2.0 retrieval tools on the one MCP server: original files (find, retrieve, latest version), PPTX, link
/// neighbourhood, lexical/semantic modes, optional filters (off by default), and the file-server compatibility names.
/// All data is synthetic (TEST); the vault is a temporary folder.
/// </summary>
public class RetrievalToolsTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private McpServer Server(bool withFiles = true) =>
        new(_env.Get<QueryEngine>(), _env.Get<Store>(), _env.Get<MindoraOptions>(), withFiles ? _env.Get<RetrievalTools>() : null);

    private async Task Index()
    {
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        _env.Get<Store>().ResolveLinks();
        await _env.Get<VectorIndexer>().IndexPendingAsync(default);
    }

    private static async Task<(string Text, bool Error, JsonArray Content)> Call(McpServer s, string name, JsonObject args)
    {
        var r = (await s.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args } }.ToJsonString(), default))!;
        var content = r["result"]!["content"]!.AsArray();
        return (content[0]!["text"]!.GetValue<string>(), r["result"]!["isError"]!.GetValue<bool>(), content);
    }

    private void Touch(string rel, string content, DateTime modified)
    {
        var full = _env.WriteNote(rel, content);
        File.SetLastWriteTime(full, modified);
    }

    public static void WritePptx(string path, params (string Title, string Body, string[][]? Table, string? Notes)[] slides)
    {
        using var doc = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var pres = doc.AddPresentationPart();
        var ids = new P.SlideIdList();
        uint n = 256;
        foreach (var (title, body, table, notes) in slides)
        {
            var sp = pres.AddNewPart<SlidePart>();
            static P.Shape Text(uint id, string text, P.PlaceholderValues? ph) => new(
                new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "s" + id }, new P.NonVisualShapeDrawingProperties(),
                    new P.ApplicationNonVisualDrawingProperties(ph is { } v ? new P.PlaceholderShape { Type = v } : null!)),
                new P.ShapeProperties(),
                new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(text)))));
            var tree = new P.ShapeTree(new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "" }, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.GroupShapeProperties(), Text(2, title, P.PlaceholderValues.Title), Text(3, body, null));
            if (table is not null)
            {
                var t = new A.Table(new A.TableGrid(table[0].Select(_ => new A.GridColumn { Width = 1000000 })));
                foreach (var row in table) t.Append(new A.TableRow(row.Select(c => new A.TableCell(new A.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(c)))))) ) { Height = 300000 });
                tree.Append(new P.GraphicFrame(new P.NonVisualGraphicFrameProperties(new P.NonVisualDrawingProperties { Id = 4, Name = "t" }, new P.NonVisualGraphicFrameDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                    new P.Transform(), new A.Graphic(new A.GraphicData(t) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" })));
            }
            sp.Slide = new P.Slide(new P.CommonSlideData(tree));
            if (notes is not null)
            {
                var np = sp.AddNewPart<NotesSlidePart>();
                np.NotesSlide = new P.NotesSlide(new P.CommonSlideData(new P.ShapeTree(new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "" }, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(), Text(2, notes, P.PlaceholderValues.Body))));
            }
            ids.Append(new P.SlideId { Id = n++, RelationshipId = pres.GetIdOfPart(sp) });
        }
        pres.Presentation = new P.Presentation(ids);
    }

    [Fact]
    public async Task Tools_list_adds_the_file_tools_and_search_options_and_hides_the_compatibility_names()
    {
        var tools = (await Server().HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", default))!["result"]!["tools"]!.AsArray();
        var names = tools.Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["search", "fetch", "list_records", "get_project_context", "status", "find_files", "get_file", "related", "verify_answer"], names);
        var search = tools.First(t => t!["name"]!.GetValue<string>() == "search")!["inputSchema"]!["properties"]!;
        Assert.Equal(["auto", "hybrid", "lexical", "semantic"], search["mode"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.NotNull(search["folder"]);
        Assert.All(tools, t => Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>()));
        var plain = (await Server(false).HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", default))!["result"]!["tools"]!.AsArray();
        Assert.Equal(4, plain.Count);
        Assert.True((await Call(Server(false), "find_files", new JsonObject { ["query"] = "x" })).Error);
    }

    [Fact]
    public async Task Find_files_matches_cv_and_resume_groups_versions_and_marks_the_latest()
    {
        Touch("Career/CV TEST Sample 2024.md", "# CV 2024\nTEST", new DateTime(2024, 3, 1));
        Touch("Career/CV TEST Sample 2025 v2.md", "# CV 2025\nTEST", new DateTime(2025, 6, 1));
        Touch("Career/old/Resume TEST Sample.md", "# Resume\nTEST", new DateTime(2023, 1, 1));
        Touch("Notes/unrelated.md", "# other", new DateTime(2025, 7, 1));
        await Index();
        var j = JsonNode.Parse((await Call(Server(), "find_files", new JsonObject { ["query"] = "my latest cv" })).Text)!;
        Assert.Equal(3, j["total"]!.GetValue<int>());
        Assert.Equal("Career/CV TEST Sample 2025 v2.md", j["latest"]!.GetValue<string>());
        var files = j["files"]!.AsArray();
        Assert.Equal("cv test sample", files[0]!["family"]!.GetValue<string>());
        Assert.True(files[0]!["is_latest"]!.GetValue<bool>());
        Assert.False(files.Single(f => f!["path"]!.GetValue<string>().EndsWith("2024.md"))!["is_latest"]!.GetValue<bool>());
        Assert.StartsWith("source:", files[0]!["id"]!.GetValue<string>());

        var latest = JsonNode.Parse((await Call(Server(), "find_files", new JsonObject { ["query"] = "cv", ["latest_only"] = true })).Text)!;
        Assert.Equal(2, latest["returned"]!.GetValue<int>());   // the 2025 CV and the separate resume family
        var none = JsonNode.Parse((await Call(Server(), "find_files", new JsonObject { ["query"] = "nonexistent zz-file" })).Text)!;
        Assert.Equal(0, none["total"]!.GetValue<int>());
        Assert.Contains("nothing was guessed", none["note"]!.GetValue<string>());
        var after = JsonNode.Parse((await Call(Server(), "find_files", new JsonObject { ["query"] = "cv", ["modified_after"] = "2025-01-01" })).Text)!;
        Assert.Equal(1, after["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Get_file_returns_identity_text_and_optionally_the_bytes_and_reports_a_missing_file()
    {
        _env.WriteNote("Docs/TEST Offer.md", "# TEST Offer\n\nStart date 2026-01-05. Position TEST Analyst.");
        await Index();
        var (text, error, content) = await Call(Server(), "get_file", new JsonObject { ["id"] = "Docs/TEST Offer.md", ["include_content"] = true });
        Assert.False(error);
        var j = JsonNode.Parse(text)!;
        Assert.True(j["exists"]!.GetValue<bool>());
        Assert.Equal(64, j["sha256"]!.GetValue<string>().Length);
        Assert.Equal("index", j["text_source"]!.GetValue<string>());
        Assert.Contains("TEST Analyst", j["text"]!.GetValue<string>());
        Assert.Equal(2, content.Count);
        Assert.Equal("text/markdown", content[1]!["resource"]!["mimeType"]!.GetValue<string>());
        Assert.Contains("TEST Analyst", Encoding.UTF8.GetString(Convert.FromBase64String(content[1]!["resource"]!["blob"]!.GetValue<string>())));

        var missing = JsonNode.Parse((await Call(Server(), "get_file", new JsonObject { ["id"] = "Docs/No Such TEST.pdf" })).Text)!;
        Assert.False(missing["exists"]!.GetValue<bool>());
        Assert.Equal("not_found", missing["status"]!.GetValue<string>());
        Assert.True((await Call(Server(), "get_file", new JsonObject { ["id"] = "../../Windows/win.ini" })).Error);
    }

    [Fact]
    public async Task A_pptx_is_ingested_and_returned_with_slide_references_tables_and_notes()
    {
        var path = Path.Combine(_env.Vault, "Decks", "TEST Budget Review.pptx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WritePptx(path,
            ("TEST Budget Review", "Quokka-ledger rollout for the TEST program.", null, "Remember the TEST contingency."),
            ("TEST Totals", "Totals by quarter", [["Quarter", "Amount"], ["Q1", "1200"], ["Q2", "1800"]], null));
        await Index();
        var file = JsonNode.Parse((await Call(Server(), "get_file", new JsonObject { ["id"] = "Decks/TEST Budget Review.pptx" })).Text)!;
        var text = file["text"]!.GetValue<string>();
        Assert.Equal("index", file["text_source"]!.GetValue<string>());
        Assert.Contains("[slide 1]", text);
        Assert.Contains("Speaker notes: Remember the TEST contingency.", text);
        Assert.Contains("[slide 2]", text);
        Assert.Contains("| Q2 | 1800 |", text);

        var lex = JsonNode.Parse((await Call(Server(), "search", new JsonObject { ["query"] = "Quokka-ledger rollout", ["mode"] = "lexical" })).Text)!;
        var hit = lex["results"]![0]!;
        Assert.EndsWith(".pptx", hit["path"]!.GetValue<string>());
        Assert.Equal(1, hit["page"]!.GetValue<int>());
        Assert.Equal("lexical (SQLite FTS5/BM25)", lex["route"]!.GetValue<string>());
        Assert.NotNull(hit["lexical_score"]);
    }

    [Fact]
    public async Task Search_modes_and_optional_filters_return_scored_results_and_unfiltered_search_spans_all_projects()
    {
        _env.WriteNote("Projects/Alpha/notes.md", "# Alpha\n\nThe TEST zebra-cache design for Alpha.");
        _env.WriteNote("Projects/Beta/notes.md", "# Beta\n\nThe TEST zebra-cache design for Beta.");
        await Index();
        var all = JsonNode.Parse((await Call(Server(), "search", new JsonObject { ["query"] = "zebra-cache design", ["mode"] = "hybrid" })).Text)!;
        var paths = all["results"]!.AsArray().Select(r => r!["path"]!.GetValue<string>()).ToList();
        Assert.Contains(paths, p => p.Contains("alpha"));
        Assert.Contains(paths, p => p.Contains("beta"));
        Assert.Null(all["filters"]);

        var alpha = JsonNode.Parse((await Call(Server(), "search", new JsonObject { ["query"] = "zebra-cache design", ["folder"] = "Projects/Alpha" })).Text)!;
        Assert.All(alpha["results"]!.AsArray(), r => Assert.StartsWith("projects/alpha/", r!["path"]!.GetValue<string>()));
        Assert.NotEmpty(alpha["results"]!.AsArray());

        var sem = JsonNode.Parse((await Call(Server(), "search", new JsonObject { ["query"] = "zebra-cache design", ["mode"] = "semantic" })).Text)!;
        Assert.Equal("semantic (Qdrant, bge-m3)", sem["route"]!.GetValue<string>());
        Assert.NotNull(sem["results"]![0]!["semantic_score"]);
        Assert.NotEmpty(sem["results"]!.AsArray());
        Assert.True((await Call(Server(), "search", new JsonObject { ["query"] = "x", ["mode"] = "magic" })).Error);
    }

    [Fact]
    public async Task Related_returns_links_backlinks_and_shared_tags()
    {
        _env.WriteNote("Projects/Mindora TEST/Hub.md", "# Hub\n\nSee [[Spoke]] for details. #test-cluster");
        _env.WriteNote("Projects/Mindora TEST/Spoke.md", "# Spoke\n\nDetails. #test-cluster");
        _env.WriteNote("Projects/Mindora TEST/Third.md", "# Third\n\nRefers back to [[Hub]]. #test-cluster");
        await Index();
        var j = JsonNode.Parse((await Call(Server(), "related", new JsonObject { ["id"] = "Projects/Mindora TEST/Hub.md" })).Text)!;
        var rel = j["related"]!.AsArray().Select(r => (Title: r!["title"]!.GetValue<string>(), Relation: r["relation"]!.GetValue<string>())).ToList();
        Assert.Contains(rel, r => r.Title == "Spoke" && r.Relation.StartsWith("links to"));
        Assert.Contains(rel, r => r.Title == "Third" && r.Relation.StartsWith("linked from"));
        Assert.Contains(rel, r => r.Title == "Spoke" && r.Relation.Contains("tag"));
    }

    [Fact]
    public async Task The_old_filesystem_tool_names_still_work_inside_the_vault_only()
    {
        _env.WriteNote("Certifications/TEST Cert.md", "# TEST Cert\nline two\nline three");
        await Index();
        var s = Server();
        Assert.Equal("Allowed directories:\n" + Path.GetFullPath(_env.Vault).TrimEnd(Path.DirectorySeparatorChar), (await Call(s, "list_allowed_directories", [])).Text);
        var abs = Path.Combine(_env.Vault, "Certifications", "TEST Cert.md").Replace('\\', '/');
        Assert.Equal("# TEST Cert\nline two\nline three", (await Call(s, "read_text_file", new JsonObject { ["path"] = abs })).Text);
        Assert.Equal("# TEST Cert\nline two", (await Call(s, "read_text_file", new JsonObject { ["path"] = "Certifications/TEST Cert.md", ["head"] = 2 })).Text);
        Assert.Contains("TEST Cert.md", (await Call(s, "search_files", new JsonObject { ["path"] = "Certifications", ["pattern"] = "*.md" })).Text);
        Assert.Contains("[FILE] TEST Cert.md", (await Call(s, "list_directory", new JsonObject { ["path"] = "Certifications" })).Text);
        Assert.Contains("\"sha256\"", (await Call(s, "get_file_info", new JsonObject { ["path"] = "Certifications/TEST Cert.md" })).Text);
        Assert.Contains("TEST Cert", (await Call(s, "read_multiple_files", new JsonObject { ["paths"] = new JsonArray("Certifications/TEST Cert.md", "nope.md") })).Text);
        var outside = await Call(s, "read_text_file", new JsonObject { ["path"] = "C:/Windows/win.ini" });
        Assert.True(outside.Error);
        Assert.Contains("inside the vault", outside.Text);
        Assert.Contains(_env.Get<Store>().RecentAudit(20, "mcp.call"), a => a.Subject == "read_text_file");
    }
}
