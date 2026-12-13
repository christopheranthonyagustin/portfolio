using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Mindora.Core.Evaluation;
using UglyToad.PdfPig.Writer;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Mindora.App.Evaluation;

/// <summary>
/// Writes a fixture dataset's documents into a fresh folder (a temporary vault). Markdown and text are written as is;
/// PDF, DOCX and XLSX are generated from their text so the real extractors run on them. The folder is keyed by the
/// dataset's content hash and rebuilt when the dataset changes.
/// </summary>
public static class FixtureCorpus
{
    public static string Materialize(BenchmarkDataset d, string root)
    {
        var dir = Path.Combine(root, $"{d.Id}-{d.Version}-{d.ContentHash}");
        var marker = Path.Combine(dir, ".complete");
        if (File.Exists(marker)) return Path.Combine(dir, "vault");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var vault = Path.Combine(dir, "vault");
        Directory.CreateDirectory(vault);
        foreach (var doc in d.Documents)
        {
            var rel = doc.Path.Replace('\\', '/');
            if (rel.Contains("..") || Path.IsPathRooted(rel)) throw new InvalidDataException($"Fixture path must be relative and inside the corpus: {doc.Path}");
            var full = Path.Combine(vault, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            switch (ext)
            {
                case ".pdf": WritePdf(full, doc.Pages ?? [doc.Content ?? ""]); break;
                case ".docx": WriteDocx(full, doc.Content ?? ""); break;
                case ".xlsx": WriteXlsx(full, doc.Sheets ?? []); break;
                default: File.WriteAllText(full, (doc.Content ?? "").Replace("\r\n", "\n")); break;
            }
            // Stable timestamps: the corpus is identical on every run.
            File.SetLastWriteTimeUtc(full, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }
        File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
        return vault;
    }

    private static void WritePdf(string path, IEnumerable<string> pages)
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            var y = 800.0;
            foreach (var para in text.Replace("\r", "").Split('\n'))
                foreach (var line in Wrap(para, 95))
                {
                    if (y < 40) { page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4); y = 800; }
                    page.AddText(Ascii(line), 10, new UglyToad.PdfPig.Core.PdfPoint(40, y), font);
                    y -= 14;
                }
        }
        File.WriteAllBytes(path, b.Build());
    }

    private static void WriteDocx(string path, string content)
    {
        using var d = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = d.AddMainDocumentPart();
        var body = new W.Body();
        var lines = content.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith('|'))
            {
                var table = new W.Table();
                for (; i < lines.Length && lines[i].StartsWith('|'); i++)
                {
                    var cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToList();
                    if (cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':'))) continue;
                    table.Append(new W.TableRow(cells.Select(c => new W.TableCell(new W.Paragraph(new W.Run(new W.Text(c) { Space = SpaceProcessingModeValues.Preserve }))))));
                }
                i--;
                body.Append(table);
                continue;
            }
            var level = line.TakeWhile(ch => ch == '#').Count();
            if (level is > 0 and <= 3 && line.Length > level && line[level] == ' ')
                body.Append(new W.Paragraph(new W.ParagraphProperties(new W.ParagraphStyleId { Val = "Heading" + level }), new W.Run(new W.Text(line[(level + 1)..].Trim()))));
            else if (line.Trim().Length > 0)
                body.Append(new W.Paragraph(new W.Run(new W.Text(line) { Space = SpaceProcessingModeValues.Preserve })));
        }
        main.Document = new W.Document(body);
    }

    private static void WriteXlsx(string path, Dictionary<string, List<List<string>>> sheets)
    {
        using var d = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wb = d.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var sheetsEl = wb.Workbook.AppendChild(new Sheets());
        uint id = 1;
        foreach (var (name, rows) in sheets)
        {
            var ws = wb.AddNewPart<WorksheetPart>();
            ws.Worksheet = new Worksheet(new SheetData(rows.Select(r => new Row(r.Select(v => double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
                ? new Cell { CellValue = new CellValue(v) }
                : new Cell { CellValue = new CellValue(v), DataType = CellValues.String })))));
            sheetsEl.Append(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = id++, Name = name });
        }
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        if (text.Length == 0) { yield return ""; yield break; }
        var line = new System.Text.StringBuilder();
        foreach (var w in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + w.Length + 1 > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(w);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    /// <summary>The standard PDF fonts cover Latin-1 only; other characters are replaced (fixture PDFs are English).</summary>
    private static string Ascii(string s) => new(s.Select(ch => ch < 256 ? ch : '?').ToArray());
}
