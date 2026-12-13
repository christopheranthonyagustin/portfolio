using System.Drawing;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using System.Drawing.Imaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Infrastructure.Extraction;
using UglyToad.PdfPig.Writer;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Mindora.Tests.Integration;

public static class DocFixtures
{
    public static string Pdf(string dir, params string[] pages)
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            var y = 750.0;
            foreach (var line in text.Split('\n'))
            {
                page.AddText(line, 11, new UglyToad.PdfPig.Core.PdfPoint(50, y), font);
                y -= 16;
            }
        }
        var path = Path.Combine(dir, "doc.pdf");
        File.WriteAllBytes(path, b.Build());
        return path;
    }

    public static string Docx(string dir)
    {
        var path = Path.Combine(dir, "doc.docx");
        using var d = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = d.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body(
            new W.Paragraph(new W.ParagraphProperties(new W.ParagraphStyleId { Val = "Heading1" }), new W.Run(new W.Text("Deployment Guide"))),
            new W.Paragraph(new W.Run(new W.Text("Install the worker and register the login task."))),
            new W.Table(
                new W.TableRow(new W.TableCell(new W.Paragraph(new W.Run(new W.Text("Step")))), new W.TableCell(new W.Paragraph(new W.Run(new W.Text("Command"))))),
                new W.TableRow(new W.TableCell(new W.Paragraph(new W.Run(new W.Text("1")))), new W.TableCell(new W.Paragraph(new W.Run(new W.Text("install.ps1"))))))));
        return path;
    }

    public static string Xlsx(string dir)
    {
        var path = Path.Combine(dir, "book.xlsx");
        using var d = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wb = d.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var ws = wb.AddNewPart<WorksheetPart>();
        ws.Worksheet = new Worksheet(new SheetData(
            new Row(new Cell { CellValue = new CellValue("Project"), DataType = CellValues.String }, new Cell { CellValue = new CellValue("Budget"), DataType = CellValues.String }),
            new Row(new Cell { CellValue = new CellValue("Jarvis Home"), DataType = CellValues.String }, new Cell { CellValue = new CellValue("1200") })));
        var sheets = wb.Workbook.AppendChild(new Sheets());
        sheets.Append(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = "Budgets" });
        return path;
    }

    public static string TextImage(string dir, string text, string name = "img.png")
    {
        var path = Path.Combine(dir, name);
        using var bmp = new Bitmap(1400, 220);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var f = new Font("Arial", 40, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString(text, f, Brushes.Black, 20, 70);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }
}

public class DocumentLoaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mindora-docs-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task Pdf_text_is_extracted_per_page()
    {
        var path = DocFixtures.Pdf(_dir, "Quarterly plan for Mindora\nShip hybrid retrieval", "Second page mentions Qdrant snapshots");
        var r = await new PdfExtractor().ExtractAsync(path, default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(2, r.Segments.Count);
        Assert.Equal(1, r.Segments[0].Page);
        Assert.Contains("hybrid retrieval", r.Segments[0].Text);
        Assert.Contains("Qdrant", r.Segments[1].Text);
        Assert.Equal("2", r.Metadata["pages"]);
    }

    [Fact]
    public async Task Pdf_without_text_layer_fails_honestly()
    {
        var b = new PdfDocumentBuilder();
        b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        var path = Path.Combine(_dir, "blank.pdf");
        File.WriteAllBytes(path, b.Build());
        var r = await new PdfExtractor().ExtractAsync(path, default);
        Assert.False(r.Success);
        Assert.Contains("no extractable text", r.Error);
    }

    [Fact]
    public async Task Docx_headings_paragraphs_and_tables_are_extracted()
    {
        var r = await new DocxExtractor().ExtractAsync(DocFixtures.Docx(_dir), default);
        Assert.True(r.Success, r.Error);
        Assert.Contains("# Deployment Guide", r.FullText);
        Assert.Contains("| Step | Command |", r.FullText);
        Assert.Contains("| 1 | install.ps1 |", r.FullText);
    }

    [Fact]
    public async Task Xlsx_sheets_become_tables_with_sheet_provenance()
    {
        var r = await new XlsxExtractor().ExtractAsync(DocFixtures.Xlsx(_dir), default);
        Assert.True(r.Success, r.Error);
        var seg = Assert.Single(r.Segments);
        Assert.Equal("Budgets", seg.Sheet);
        Assert.Contains("| Jarvis Home | 1200 |", seg.Text);
    }

    [Fact]
    public async Task Html_main_content_headings_code_tables_and_links_are_extracted()
    {
        var path = Path.Combine(_dir, "page.html");
        File.WriteAllText(path, """
            <html><head><title>Guide</title><link rel="canonical" href="https://example.com/guide"></head><body>
            <nav>menu junk</nav><script>evil()</script>
            <main><h1>Setup</h1><p>Run the installer.</p><pre>mindora scan</pre>
            <table><tr><th>Key</th><th>Value</th></tr><tr><td>Port</td><td>47821</td></tr></table>
            <a href="https://docs.example.com">docs</a></main><footer>footer junk</footer></body></html>
            """);
        var r = await new HtmlExtractor().ExtractAsync(path, default);
        Assert.True(r.Success);
        Assert.Contains("# Setup", r.FullText);
        Assert.Contains("```\nmindora scan\n```", r.FullText);
        Assert.Contains("| Port | 47821 |", r.FullText);
        Assert.DoesNotContain("menu junk", r.FullText);
        Assert.DoesNotContain("evil()", r.FullText);
        Assert.Equal("https://example.com/guide", r.Metadata["url"]);
        Assert.Contains("https://docs.example.com", r.Urls);
    }

    [Fact]
    public async Task Plain_text_rejects_binary_content()
    {
        var path = Path.Combine(_dir, "x.txt");
        File.WriteAllBytes(path, [0x41, 0x00, 0x42]);
        Assert.False((await new PlainTextExtractor().ExtractAsync(path, default)).Success);
    }
}

public class MediaExtractionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mindora-media-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [SkippableFact]
    public async Task Windows_ocr_reads_text_from_an_image()
    {
        var ocr = new WindowsOcrImageToText(new MediaOptions());
        Skip.IfNot(await ocr.IsAvailableAsync(default), "No Windows OCR language installed on this machine.");
        var r = await ocr.ExtractAsync(DocFixtures.TextImage(_dir, "Mindora hybrid retrieval 2026"), default);
        Assert.True(r.Success, r.Error);
        Assert.Contains("Mindora", r.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("retrieval", r.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MediaStatus.Processed, r.MediaStatus);
    }

    [SkippableFact]
    public async Task Blank_image_reports_failure_not_success()
    {
        var ocr = new WindowsOcrImageToText(new MediaOptions());
        Skip.IfNot(await ocr.IsAvailableAsync(default), "No Windows OCR language installed on this machine.");
        var path = Path.Combine(_dir, "blank.png");
        using (var bmp = new Bitmap(200, 200)) { using var g = Graphics.FromImage(bmp); g.Clear(Color.White); bmp.Save(path, ImageFormat.Png); }
        var r = await ocr.ExtractAsync(path, default);
        Assert.False(r.Success);
        Assert.Contains("no text", r.Error);
    }

    [Fact]
    public async Task Unconfigured_transcription_is_reported_as_unavailable()
    {
        var t = new WhisperCppTranscriber(new MediaOptions { FfmpegPath = "", WhisperPath = "", WhisperModelPath = "" }, _dir);
        Assert.False(t.IsAvailable);
        var r = await t.TranscribeAsync(Path.Combine(_dir, "a.mp3"), default);
        Assert.False(r.Success);
        Assert.Equal(MediaStatus.Unavailable, r.MediaStatus);
    }
}
