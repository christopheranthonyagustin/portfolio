using Mindora.Core.Model;
using Mindora.Infrastructure.Ingestion;

namespace Mindora.Tests.Unit;

public class ExtractedTextNoteTests
{
    [Fact]
    public void Rows_with_the_same_cells_become_a_table_and_other_lines_stay_as_written()
    {
        var md = ExtractedTextNote.Render("TEST FORM\nName | Relationship | Employer\nTEST Person A | Friend | Example Co\nTEST Person B | Cousin | Example Ltd\nSigned 11/28/2026");
        Assert.Equal("TEST FORM\n\n| Name | Relationship | Employer |\n| --- | --- | --- |\n| TEST Person A | Friend | Example Co |\n| TEST Person B | Cousin | Example Ltd |\n\nSigned 11/28/2026", md);
    }

    [Fact]
    public void Text_that_Obsidian_would_read_as_structure_stays_text()
    {
        var md = ExtractedTextNote.Render("# 05-01 Unit\n- dash item\n1. numbered\nsee [[x]] and #tag and %%c%%\nA single | row");
        Assert.Equal("\\# 05-01 Unit\n\\- dash item\n\\1. numbered\nsee \\[\\[x]] and \\#tag and \\%\\%c\\%\\%\nA single | row", md);
    }

    [Fact]
    public void The_note_has_one_section_per_page_and_its_provenance()
    {
        var r = new ExtractionResult
        {
            Success = true, Extractor = "pdfpig", Metadata = new Dictionary<string, string> { ["pages"] = "2" },
            Segments = [new("first page", null, 1), new("second page", null, 2)]
        };
        var note = ExtractedTextNote.Build(r, "K/Evidence/Attachments/chatgpt/TEST.pdf", "K/Evidence/Attachments/chatgpt/TEST.md", new string('a', 64), new DateTime(2026, 12, 8, 1, 2, 0, DateTimeKind.Utc));
        Assert.Contains("mindora_id: \"document:text:aaaaaaaaaaaaaaaa\"", note);
        Assert.Contains("source_file: \"[[K/Evidence/Attachments/chatgpt/TEST.pdf]]\"", note);
        Assert.Contains("attachment_note: \"[[K/Evidence/Attachments/chatgpt/TEST]]\"", note);
        Assert.Contains("extracted_at: \"2026-12-08T01:02:00Z\"", note);
        Assert.Contains("## Page 1\n\nfirst page", note.Replace("\r\n", "\n"));
        Assert.Contains("## Page 2\n\nsecond page", note.Replace("\r\n", "\n"));
    }
}
