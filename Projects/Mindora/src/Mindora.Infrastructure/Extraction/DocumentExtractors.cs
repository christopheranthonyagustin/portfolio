using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using UglyToad.PdfPig;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Mindora.Infrastructure.Extraction;

public static partial class ExtractionText
{
    [GeneratedRegex(@"https?://[^\s<>""')\]]+")]
    public static partial Regex UrlRegex();

    public static IReadOnlyList<string> Urls(string text) =>
        UrlRegex().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ';')).Distinct().ToList();

    public static async Task<string> ReadTextAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }
}

public sealed class MarkdownExtractor : IExtractor
{
    public string Name => "markdown";
    public IReadOnlyCollection<string> Extensions => [".md", ".markdown"];
    public SourceKind Kind => SourceKind.VaultNote;

    public async Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        var text = await ExtractionText.ReadTextAsync(path, ct);
        var note = ObsidianParser.Parse(text, System.IO.Path.GetFileNameWithoutExtension(path));
        var meta = new Dictionary<string, string> { ["title"] = note.Title ?? "" };
        if (!note.FrontmatterValid) meta["frontmatter"] = "invalid";
        return new ExtractionResult
        {
            Success = true, Extractor = Name, Metadata = meta,
            Segments = [new ExtractedSegment(note.Body)],
            Urls = ExtractionText.Urls(note.Body)
        };
    }
}

public sealed class PlainTextExtractor : IExtractor
{
    public string Name => "plaintext";
    public IReadOnlyCollection<string> Extensions => [".txt", ".csv", ".tsv", ".json", ".log", ".xml", ".yaml", ".yml", ".rst"];
    public SourceKind Kind => SourceKind.Document;

    public async Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        var text = await ExtractionText.ReadTextAsync(path, ct);
        if (text.Contains('\0')) return ExtractionResult.Fail(Name, "File appears to be binary, not text.");
        return new ExtractionResult { Success = true, Extractor = Name, Segments = [new ExtractedSegment(text)], Urls = ExtractionText.Urls(text) };
    }
}

/// <summary>
/// PDF text via PdfPig. A PDF without a text layer (a scan, or a certificate exported as an image) is rendered page by page
/// with the Windows PDF renderer and read with the OCR engine, when one is given. Before 2026-12-06 such PDFs failed
/// outright: 21 of the 38 extraction failures in the vault were image-only certificates.
/// </summary>
public sealed class PdfExtractor(IImageToText? ocr = null, string? tempRoot = null, int maxOcrPages = 30) : IExtractor
{
    public string Name => "pdfpig";
    public IReadOnlyCollection<string> Extensions => [".pdf"];
    public SourceKind Kind => SourceKind.Document;
    private const string NoTextLayer = "no extractable text layer";
    private const string ParseFailed = "PDF could not be parsed: ";

    public async Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        var result = ExtractTextLayer(path, ct);
        // Image-only pages, and files PdfPig cannot parse (malformed exports) that the Windows PDF renderer may still draw.
        var unparsed = result.Error?.StartsWith(ParseFailed, StringComparison.Ordinal) == true;
        if (result.Success || result.Error is null || !(result.Error.Contains(NoTextLayer) || unparsed)) return result;
        var meta = new Dictionary<string, string>(result.Metadata);
        if (unparsed) meta["pdfpig_error"] = result.Error!;
        var viaOcr = await OcrPagesAsync(path, meta, ct);
        if (viaOcr is not null) return viaOcr;
        if (unparsed) return ocr is null ? result : result with { Error = result.Error + (meta.TryGetValue("ocr_error", out var oe) ? $" Rendering for OCR also failed ({oe})." : " OCR of the rendered pages found no text."), Metadata = meta };
        var why = ocr is null ? "OCR of PDF pages is not configured."
            : "OCR of the rendered pages found no text" + (meta.TryGetValue("ocr_error", out var e) ? $" ({e})." : ".");
        return result with { Error = result.Error.Replace("OCR of PDF pages is not performed.", why), Metadata = meta };
    }

    private async Task<ExtractionResult?> OcrPagesAsync(string path, Dictionary<string, string> meta, CancellationToken ct)
    {
        if (ocr is null || !await ocr.IsAvailableAsync(ct)) return null;
        var work = Path.Combine(tempRoot ?? Path.GetTempPath(), "pdf-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            var segments = new List<ExtractedSegment>();
            var pages = (uint)Math.Min(pdf.PageCount, (uint)maxOcrPages);
            for (uint i = 0; i < pages; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = pdf.GetPage(i);
                var png = Path.Combine(work, $"page-{i + 1}.png");
                using (var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                {
                    // About 200 dpi for an A4 or Letter page: enough for OCR, under the engine's maximum dimension.
                    await page.RenderToStreamAsync(mem, new Windows.Data.Pdf.PdfPageRenderOptions
                    {
                        DestinationWidth = (uint)Math.Clamp(page.Size.Width * 200 / 72, 1200, 2400),
                        BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId
                    });
                    await using var fs = File.Create(png);
                    await System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(mem.GetInputStreamAt(0)).CopyToAsync(fs, ct);
                }
                var r = await ocr.ExtractAsync(png, ct);
                // A chart or a photo makes OCR emit symbol noise ("o o c o O a a"); noise is not knowledge, so it is not indexed.
                if (r.Success) segments.AddRange(r.Segments.Where(s => LooksLikeText(s.Text)).Select(s => new ExtractedSegment(s.Text, null, (int)i + 1)));
                else continue;
                if (!r.Segments.Any(s => LooksLikeText(s.Text))) meta[$"ocr_page_{i + 1}"] = "dropped: recognised text was mostly symbol noise";
            }
            meta["ocr"] = $"{ocr.Name} on rendered pages ({pages} of {pdf.PageCount})";
            if (segments.Count == 0) return null;
            return new ExtractionResult
            {
                Success = true, Extractor = Name + "+ocr", Segments = segments, Metadata = meta,
                Urls = segments.SelectMany(s => ExtractionText.Urls(s.Text)).Distinct().ToList()
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            meta["ocr_error"] = ex.Message;
            return null;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* temp cleanup best effort */ }
        }
    }

    /// <summary>At least 8 words and at least half of them real words (three or more letters).</summary>
    public static bool LooksLikeText(string text)
    {
        var words = text.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 8) return false;
        return words.Count(w => w.Count(char.IsLetter) >= 3) >= words.Length * 0.5;
    }

    private ExtractionResult ExtractTextLayer(string path, CancellationToken ct)
    {
        try
        {
            using var doc = PdfDocument.Open(path);
            var segments = new List<ExtractedSegment>();
            var urls = new List<string>();
            foreach (var page in doc.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                var words = page.GetWords().ToList();
                var text = RebuildLines(words);
                if (text.Trim().Length > 0) segments.Add(new ExtractedSegment(text, null, page.Number));
                urls.AddRange(page.GetHyperlinks().Select(h => h.Uri).Where(u => !string.IsNullOrEmpty(u))!);
            }
            var meta = new Dictionary<string, string> { ["pages"] = doc.NumberOfPages.ToString() };
            if (!string.IsNullOrWhiteSpace(doc.Information.Title)) meta["title"] = doc.Information.Title!;
            if (!string.IsNullOrWhiteSpace(doc.Information.Author)) meta["author"] = doc.Information.Author!;
            if (segments.Count == 0)
                return ExtractionResult.Fail(Name, $"PDF has {doc.NumberOfPages} page(s) but no extractable text layer (scanned/image-only PDF). OCR of PDF pages is not performed.", MediaStatus.Failed) with { Metadata = meta };
            urls.AddRange(segments.SelectMany(s => ExtractionText.Urls(s.Text)));
            return new ExtractionResult { Success = true, Extractor = Name, Segments = segments, Metadata = meta, Urls = urls.Distinct().ToList() };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ExtractionResult.Fail(Name, ParseFailed + ex.Message);
        }
    }

    /// <summary>
    /// Words in reading order. Words whose baselines are within about half a letter height form one line, so a superscript
    /// ("13th", "1st") stays in its line. Then column handling (2026-12-07: an offer letter's two-column benefits table read
    /// as one interleaved sentence):
    /// <list type="bullet">
    /// <item>Three or more lines that share a vertical blank strip (a gutter) form a table. When every line has text on both
    /// sides, the rows are key/value rows and stay rows, cells joined by " | ". When cells wrap (some lines have text on one
    /// side only), the table is a set of lists and is read column by column.</item>
    /// <item>Elsewhere a wide gap inside a line is written as " | ".</item>
    /// </list>
    /// </summary>
    public static string RebuildLines(IEnumerable<(string Text, double Left, double Right, double Bottom, double Height)> input)
    {
        var words = input.Where(w => w.Text.Length > 0).ToList();
        if (words.Count == 0) return "";
        var heights = words.Select(w => w.Height).OrderBy(h => h).ToList();
        var lineHeight = Math.Max(1, heights[heights.Count / 2]);
        var tolerance = Math.Max(2, 0.45 * lineHeight);
        var minGap = Math.Max(2 * lineHeight, 12);

        var lines = new List<List<(string Text, double Left, double Right, double Bottom, double Height)>>();
        var lineBottoms = new List<double>();
        // A superscript ("th" in "13th") is short, in a smaller font, raised, and right beside a word of normal size: it
        // belongs to that word's line. Small text that is not beside a larger word (a sidebar in a small font) is ordinary text.
        var baseOf = new Dictionary<int, int>();
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.Text.Length > 3) continue;
            var b = Enumerable.Range(0, words.Count).Where(k => k != i && words[k].Height >= 1.25 * w.Height
                    && w.Bottom - words[k].Bottom > 0.5 && w.Bottom - words[k].Bottom <= 0.8 * words[k].Height
                    && (Math.Abs(w.Left - words[k].Right) <= words[k].Height || Math.Abs(words[k].Left - w.Right) <= words[k].Height))
                .Select(k => (int?)k).FirstOrDefault();
            if (b is { } bk) baseOf[i] = bk;
        }
        var lineOf = new Dictionary<int, int>();
        foreach (var i in Enumerable.Range(0, words.Count).Where(i => !baseOf.ContainsKey(i)).OrderByDescending(i => words[i].Bottom).ThenBy(i => words[i].Left))
        {
            if (lines.Count == 0 || lineBottoms[^1] - words[i].Bottom > tolerance) { lines.Add([]); lineBottoms.Add(words[i].Bottom); }
            lines[^1].Add(words[i]);
            lineOf[i] = lines.Count - 1;
        }
        foreach (var (i, b) in baseOf)
            if (lineOf.TryGetValue(b, out var line)) lines[line].Add(words[i]);
            else { lines.Add([words[i]]); lineBottoms.Add(words[i].Bottom); }
        foreach (var l in lines) l.Sort((a, b) => a.Left.CompareTo(b.Left));

        string Row(IEnumerable<(string Text, double Left, double Right, double Bottom, double Height)> ws)
        {
            var sb = new StringBuilder();
            (string Text, double Left, double Right, double Bottom, double Height)? prev = null;
            foreach (var w in ws)
            {
                // A bullet glyph set apart from its item is not a cell boundary.
                if (prev is { } p) sb.Append(w.Left - p.Right > minGap && !(p.Text.Length == 1 && !char.IsLetterOrDigit(p.Text[0])) ? " | " : " ");
                sb.Append(w.Text);
                prev = w;
            }
            return sb.ToString();
        }

        // A filled-in form (2026-12-08): a long answer can end just short of the next column ("...liquidation/insolvency"
        // then "SGD 6400" at the Salary column), leaving a gap of only about two word spaces. The column strip may narrow to
        // such a gap, but never to an ordinary space between words.
        var spaces = lines.SelectMany(l => l.Zip(l.Skip(1), (a, b) => b.Left - a.Right)).Where(g => g > 0 && g < lineHeight).OrderBy(g => g).ToList();
        var minStrip = spaces.Count == 0 ? 6 : Math.Clamp(1.6 * spaces[spaces.Count / 2], 3, 6);
        var output = new List<string>();
        for (var i = 0; i < lines.Count;)
        {
            if (TableRun(lines, lineBottoms, i, minGap, 1.8 * lineHeight, minStrip) is { } run)
            {
                var block = lines.Skip(i).Take(run.End - i).ToList();
                // Key/value rows ("Position : Analyst") have text on both sides of every line and no list items.
                static bool Marker(string t) => t is "•" or "▪" or "●" or "-" or "–" or "*";
                if (block.All(l => l.Any(w => w.Right <= run.Gutter) && l.Any(w => w.Left >= run.Gutter))
                    && !block.Any(l => Marker(l[0].Text) || l.FirstOrDefault(w => w.Left >= run.Gutter) is { } r && Marker(r.Text)))
                    output.AddRange(block.Select(l => Row(l.Where(w => w.Right <= run.Gutter)) + " | " + Row(l.Where(w => w.Left >= run.Gutter))));
                else
                {
                    output.AddRange(block.Select(l => Row(l.Where(w => w.Right <= run.Gutter))).Where(s => s.Length > 0));
                    output.AddRange(block.Select(l => Row(l.Where(w => w.Left >= run.Gutter))).Where(s => s.Length > 0));
                }
                i = run.End;
                continue;
            }
            output.Add(Row(lines[i]));
            i++;
        }
        return string.Join('\n', output);
    }

    /// <summary>
    /// A run of at least three lines from <paramref name="start"/>, without a paragraph break, that a vertical blank strip divides, with text on both
    /// sides in at least three of them. Returns the end (exclusive) and the x position of the strip.
    /// </summary>
    private static (int End, double Gutter)? TableRun(List<List<(string Text, double Left, double Right, double Bottom, double Height)>> lines, List<double> bottoms, int start, double minGap, double paragraphGap, double minStrip = 6)
    {
        var first = lines[start];
        (int End, double Gutter)? best = null;
        for (var k = 1; k < first.Count; k++)
        {
            double lo = first[k - 1].Right, hi = first[k].Left;
            if (hi - lo <= minGap || first[k - 1].Text.Length == 1 && !char.IsLetterOrDigit(first[k - 1].Text[0])) continue;
            var both = 1;
            var j = start + 1;
            for (; j < lines.Count; j++)
            {
                if (bottoms[j - 1] - bottoms[j] > paragraphGap) break;   // a blank space between paragraphs ends a table
                // The line's widest free space overlapping the strip: the strip narrows to it, or the run ends.
                var l = lines[j];
                double freeLo = double.NegativeInfinity, nlo = 0, nhi = 0;
                var found = false;
                for (var m = 0; m <= l.Count; m++)
                {
                    var freeHi = m < l.Count ? l[m].Left : double.PositiveInfinity;
                    double a = Math.Max(lo, freeLo), b = Math.Min(hi, freeHi);
                    if (b - a > minStrip && (!found || b - a > nhi - nlo)) { (nlo, nhi, found) = (a, b, true); }
                    if (m < l.Count) freeLo = l[m].Right;
                }
                if (!found) break;
                (lo, hi) = (nlo, nhi);
                if (l[0].Left < lo && l[^1].Right > hi) both++;
            }
            if (j - start >= 3 && both >= 3 && (best is null || j > best.Value.End)) best = (j, (lo + hi) / 2);
        }
        return best;
    }

    private static string RebuildLines(List<UglyToad.PdfPig.Content.Word> words) =>
        // Height is the font size, not the glyph box: "on", "-" and "per" have short boxes but are not superscripts.
        // Bottom is the baseline, not the box: a box with descenders ("Migrating") sits lower than one without ("to the").
        RebuildLines(words.Select(w => (w.Text, w.BoundingBox.Left, w.BoundingBox.Right, w.Letters.Count > 0 ? w.Letters[0].StartBaseLine.Y : w.BoundingBox.Bottom,
            w.Letters.Count > 0 && w.Letters.Average(l => l.PointSize) is > 0 and var size ? size : w.BoundingBox.Height)));
}

public sealed class DocxExtractor : IExtractor
{
    public string Name => "openxml-docx";
    public IReadOnlyCollection<string> Extensions => [".docx"];
    public SourceKind Kind => SourceKind.Document;

    public Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = WordprocessingDocument.Open(fs, false);
            var body = doc.MainDocumentPart?.Document?.Body;
            if (body is null) return Task.FromResult(ExtractionResult.Fail(Name, "DOCX has no document body."));
            var sb = new StringBuilder();
            foreach (var el in body.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                switch (el)
                {
                    case W.Paragraph p:
                        var text = p.InnerText;
                        var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
                        var level = HeadingLevel(style);
                        if (text.Trim().Length == 0) { sb.Append('\n'); continue; }
                        sb.Append(level > 0 ? new string('#', level) + " " + text : text).Append('\n');
                        break;
                    case W.Table t:
                        sb.Append('\n');
                        var first = true;
                        foreach (var row in t.Elements<W.TableRow>())
                        {
                            var cells = row.Elements<W.TableCell>().Select(c => c.InnerText.Replace("|", "\\|").Trim()).ToList();
                            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                            if (first) { sb.Append("|").Append(string.Concat(cells.Select(_ => " --- |"))).Append('\n'); first = false; }
                        }
                        sb.Append('\n');
                        break;
                }
            }
            var urls = doc.MainDocumentPart!.HyperlinkRelationships.Select(h => h.Uri.ToString()).ToList();
            var meta = new Dictionary<string, string>();
            var title = doc.PackageProperties.Title;
            if (!string.IsNullOrWhiteSpace(title)) meta["title"] = title!;
            var all = sb.ToString();
            if (all.Trim().Length == 0) return Task.FromResult(ExtractionResult.Fail(Name, "DOCX contains no text."));
            return Task.FromResult(new ExtractionResult
            {
                Success = true, Extractor = Name, Segments = [new ExtractedSegment(all)], Metadata = meta,
                Urls = urls.Concat(ExtractionText.Urls(all)).Distinct().ToList()
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(ExtractionResult.Fail(Name, "DOCX could not be parsed: " + ex.Message));
        }
    }

    private static int HeadingLevel(string style)
    {
        var m = Regex.Match(style, @"^(?:Heading|heading)\s?(\d)$");
        if (m.Success) return Math.Clamp(int.Parse(m.Groups[1].Value), 1, 6);
        return style.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }
}

public sealed class XlsxExtractor : IExtractor
{
    public string Name => "openxml-xlsx";
    public IReadOnlyCollection<string> Extensions => [".xlsx", ".xlsm"];
    public SourceKind Kind => SourceKind.Document;
    private const int MaxRowsPerSheet = 2000;

    public Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = SpreadsheetDocument.Open(fs, false);
            var wb = doc.WorkbookPart;
            if (wb?.Workbook?.Sheets is null) return Task.FromResult(ExtractionResult.Fail(Name, "Workbook has no sheets."));
            var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(s => s.InnerText).ToArray() ?? [];
            var segments = new List<ExtractedSegment>();
            var truncated = new List<string>();
            foreach (var sheet in wb.Workbook.Sheets.Elements<Sheet>())
            {
                ct.ThrowIfCancellationRequested();
                if (sheet.Id?.Value is null || wb.GetPartById(sheet.Id.Value) is not WorksheetPart wsp) continue;
                var sb = new StringBuilder();
                var rows = 0;
                var header = true;
                if (wsp.Worksheet is null) continue;
                foreach (var row in wsp.Worksheet.Descendants<Row>())
                {
                    if (++rows > MaxRowsPerSheet) { truncated.Add(sheet.Name!); break; }
                    var values = row.Elements<Cell>().Select(c => CellText(c, shared).Replace("|", "\\|")).ToList();
                    if (values.All(v => v.Length == 0)) continue;
                    sb.Append("| ").Append(string.Join(" | ", values)).Append(" |\n");
                    if (header) { sb.Append('|').Append(string.Concat(values.Select(_ => " --- |"))).Append('\n'); header = false; }
                }
                if (sb.Length > 0) segments.Add(new ExtractedSegment(sb.ToString(), sheet.Name, null, sheet.Name));
            }
            var meta = new Dictionary<string, string> { ["sheets"] = segments.Count.ToString() };
            if (truncated.Count > 0) meta["truncated_sheets"] = string.Join(",", truncated);
            if (segments.Count == 0) return Task.FromResult(ExtractionResult.Fail(Name, "Workbook contains no cell values."));
            return Task.FromResult(new ExtractionResult { Success = true, Extractor = Name, Segments = segments, Metadata = meta });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(ExtractionResult.Fail(Name, "XLSX could not be parsed: " + ex.Message));
        }
    }

    private static string CellText(Cell c, string[] shared)
    {
        var v = c.CellValue?.Text ?? c.InnerText ?? "";
        if (c.DataType?.Value == CellValues.SharedString && int.TryParse(v, out var i) && i < shared.Length) return shared[i].Trim();
        if (c.DataType?.Value == CellValues.InlineString) return c.InlineString?.InnerText.Trim() ?? "";
        return v.Trim();
    }
}

public sealed class HtmlExtractor : IExtractor
{
    public string Name => "anglesharp-html";
    public IReadOnlyCollection<string> Extensions => [".html", ".htm"];
    public SourceKind Kind => SourceKind.WebPage;

    public async Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        var html = await ExtractionText.ReadTextAsync(path, ct);
        return FromHtml(html, Name);
    }

    public static ExtractionResult FromHtml(string html, string extractor)
    {
        var doc = new HtmlParser().ParseDocument(html);
        foreach (var el in doc.QuerySelectorAll("script,style,noscript,nav,footer,header,aside,form,svg,iframe").ToList()) el.Remove();
        var root = doc.QuerySelector("article") ?? doc.QuerySelector("main") ?? doc.Body;
        if (root is null) return ExtractionResult.Fail(extractor, "HTML has no body.");
        var sb = new StringBuilder();
        foreach (var el in root.QuerySelectorAll("h1,h2,h3,h4,h5,h6,p,li,pre,blockquote,table,dt,dd"))
        {
            if (el.ParentElement?.Closest("table,pre,li") is not null && el.TagName is not "TABLE") continue;
            switch (el.TagName)
            {
                case var h when h.Length == 2 && h[0] == 'H':
                    sb.Append(new string('#', h[1] - '0')).Append(' ').Append(el.TextContent.Trim()).Append("\n\n");
                    break;
                case "PRE":
                    sb.Append("```\n").Append(el.TextContent.TrimEnd()).Append("\n```\n\n");
                    break;
                case "LI":
                    sb.Append("- ").Append(Collapse(el.TextContent)).Append('\n');
                    break;
                case "TABLE":
                    var first = true;
                    foreach (var row in el.QuerySelectorAll("tr"))
                    {
                        var cells = row.QuerySelectorAll("th,td").Select(c => Collapse(c.TextContent).Replace("|", "\\|")).ToList();
                        sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                        if (first) { sb.Append('|').Append(string.Concat(cells.Select(_ => " --- |"))).Append('\n'); first = false; }
                    }
                    sb.Append('\n');
                    break;
                default:
                    var t = Collapse(el.TextContent);
                    if (t.Length > 0) sb.Append(t).Append("\n\n");
                    break;
            }
        }
        var text = sb.ToString().Trim();
        if (text.Length == 0) text = Collapse(root.TextContent);
        var meta = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) meta["title"] = doc.Title!.Trim();
        var canonical = doc.QuerySelector("link[rel=canonical]")?.GetAttribute("href");
        if (!string.IsNullOrEmpty(canonical)) meta["url"] = canonical!;
        var urls = doc.QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href")!).Where(h => h.StartsWith("http")).Distinct().ToList();
        if (text.Length == 0) return ExtractionResult.Fail(extractor, "HTML contains no readable text.");
        return new ExtractionResult { Success = true, Extractor = extractor, Segments = [new ExtractedSegment(text)], Metadata = meta, Urls = urls };
    }

    private static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();
}

/// <summary>
/// PowerPoint (.pptx): slide text in reading order, tables as Markdown rows and speaker notes, one segment per slide with
/// the slide number as its page, so a citation says "slide 4". Read-only; the file is opened shared.
/// </summary>
public sealed class PptxExtractor : IExtractor
{
    public string Name => "openxml-pptx";
    public IReadOnlyCollection<string> Extensions => [".pptx", ".pptm"];
    public SourceKind Kind => SourceKind.Document;

    public Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(fs, false);
            var pres = doc.PresentationPart;
            var ids = pres?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>().ToList() ?? [];
            var segments = new List<ExtractedSegment>();
            var number = 0;
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                number++;
                if (id.RelationshipId?.Value is not { } rel || pres!.GetPartById(rel) is not DocumentFormat.OpenXml.Packaging.SlidePart slide) continue;
                var sb = new StringBuilder();
                string? title = null;
                if (slide.Slide is null) continue;
                foreach (var el in slide.Slide.Descendants().Where(e => e is DocumentFormat.OpenXml.Presentation.Shape or DocumentFormat.OpenXml.Drawing.Table))
                {
                    if (el is DocumentFormat.OpenXml.Drawing.Table table)
                    {
                        var header = true;
                        foreach (var row in table.Elements<DocumentFormat.OpenXml.Drawing.TableRow>())
                        {
                            var cells = row.Elements<DocumentFormat.OpenXml.Drawing.TableCell>().Select(c => Paragraphs(c).Replace("\n", " ").Replace("|", "\\|")).ToList();
                            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                            if (header) { sb.Append('|').Append(string.Concat(cells.Select(_ => " --- |"))).Append('\n'); header = false; }
                        }
                        continue;
                    }
                    var shape = (DocumentFormat.OpenXml.Presentation.Shape)el;
                    if (shape.TextBody is null) continue;
                    var text = Paragraphs(shape.TextBody);
                    if (text.Length == 0) continue;
                    var ph = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
                    if (title is null && (ph == DocumentFormat.OpenXml.Presentation.PlaceholderValues.Title || ph == DocumentFormat.OpenXml.Presentation.PlaceholderValues.CenteredTitle))
                        title = text.Replace("\n", " ");
                    sb.Append(text).Append('\n');
                }
                var notes = slide.NotesSlidePart?.NotesSlide is { } ns
                    ? string.Join("\n", ns.Descendants<DocumentFormat.OpenXml.Presentation.Shape>()
                        .Where(s => s.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == DocumentFormat.OpenXml.Presentation.PlaceholderValues.Body && s.TextBody is not null)
                        .Select(s => Paragraphs(s.TextBody!)).Where(t => t.Length > 0))
                    : "";
                if (notes.Length > 0) sb.Append("\nSpeaker notes: ").Append(notes).Append('\n');
                if (sb.ToString().Trim().Length == 0) continue;
                segments.Add(new ExtractedSegment(sb.ToString().Trim(), $"Slide {number}" + (title is null ? "" : ": " + title), number));
            }
            if (segments.Count == 0) return Task.FromResult(ExtractionResult.Fail(Name, "Presentation contains no text."));
            return Task.FromResult(new ExtractionResult { Success = true, Extractor = Name, Segments = segments, Metadata = new Dictionary<string, string> { ["slides"] = ids.Count.ToString() } });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(ExtractionResult.Fail(Name, "PPTX could not be parsed: " + ex.Message));
        }
    }

    private static string Paragraphs(DocumentFormat.OpenXml.OpenXmlElement container) =>
        string.Join("\n", container.Descendants<DocumentFormat.OpenXml.Drawing.Paragraph>()
            .Select(p => string.Concat(p.Descendants<DocumentFormat.OpenXml.Drawing.Text>().Select(t => t.Text)).Trim())
            .Where(t => t.Length > 0));
}
