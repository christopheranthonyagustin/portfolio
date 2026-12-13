using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Extraction;
using Mindora.Infrastructure.Ingestion;
using UglyToad.PdfPig.Writer;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Integration;

/// <summary>
/// Image-only PDFs (scans, certificates exported as pictures) are rendered by the Windows PDF renderer and read by OCR.
/// Found in the vault audit of 2026-12-06: 22 certificate PDFs had failed with "no extractable text layer", and a file
/// that failed once stayed failed even after it became readable, because "same identity, same hash" meant "unchanged".
/// </summary>
public class ScannedPdfTests : IDisposable
{
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    /// <summary>OCR stand-in: the page images are real renders; the recognised text is scripted.</summary>
    private sealed class ScriptedOcr(string text) : IImageToText
    {
        public bool Enabled { get; set; } = true;
        public int Pages { get; private set; }
        public string Name => "scripted-ocr";
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Enabled);
        public Task<ExtractionResult> ExtractAsync(string imagePath, CancellationToken ct)
        {
            Pages++;
            Assert.True(new FileInfo(imagePath).Length > 0, "the page was rendered to an image");
            return Task.FromResult(new ExtractionResult { Success = true, Extractor = Name, Segments = [new ExtractedSegment(text, "OCR text")] });
        }
    }

    /// <summary>A one-page PDF whose only content is a picture: no text layer at all.</summary>
    private static string ImageOnlyPdf(string path)
    {
        var png = WhitePng(8, 8);
        var b = new PdfDocumentBuilder();
        var page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddPng(png, new UglyToad.PdfPig.Core.PdfRectangle(50, 400, 550, 800));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, b.Build());
        return path;
    }

    /// <summary>A valid RGB PNG built in code (no binary fixture in the repository).</summary>
    private static byte[] WhitePng(int w, int h)
    {
        static uint Crc(byte[] data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var d in data) { c ^= d; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; }
            return ~c;
        }
        static byte[] BE(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
        var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            var td = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            ms.Write(BE((uint)data.Length)); ms.Write(td); ms.Write(BE(Crc(td)));
        }
        Chunk("IHDR", [.. BE((uint)w), .. BE((uint)h), 8, 2, 0, 0, 0]);
        var raw = new MemoryStream();
        for (var y = 0; y < h; y++) { raw.WriteByte(0); for (var x = 0; x < w * 3; x++) raw.WriteByte(255); }
        var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) raw.WriteTo(zs);
        Chunk("IDAT", z.ToArray());
        Chunk("IEND", []);
        return ms.ToArray();
    }

    private const string CertText = "CERTIFICATE OF COMPLETION This certifies that Jordan Sample successfully completed API Design Foundations with a score of 96 percent.";

    [Fact]
    public async Task An_image_only_pdf_is_read_by_ocr_page_by_page()
    {
        var dir = Directory.CreateTempSubdirectory("mindora-scan-").FullName;
        var pdf = ImageOnlyPdf(Path.Combine(dir, "cert.pdf"));
        var ocr = new ScriptedOcr(CertText);
        var r = await new PdfExtractor(ocr, dir).ExtractAsync(pdf, default);
        Assert.True(r.Success, r.Error);
        Assert.Equal("pdfpig+ocr", r.Extractor);
        Assert.Equal(1, ocr.Pages);
        Assert.Equal(1, r.Segments.Single().Page);
        Assert.Contains("API Design Foundations", r.FullText);
        Assert.Contains("scripted-ocr", r.Metadata["ocr"]);
        Assert.Empty(Directory.GetDirectories(dir)); // rendered page images are removed

        var without = await new PdfExtractor().ExtractAsync(pdf, default);
        Assert.False(without.Success);
        Assert.Contains("not configured", without.Error);
    }

    [Theory] // OCR of a Gantt chart in the vault produced exactly this kind of noise
    [InlineData("vsyncnppcc.ee STATW + o o c o o O o o c c o C) o C O o c o c o o c c o o c o c a a a a a a", false)]
    [InlineData("Launchpad CERTIFICATE OF COMPLETION Programming Hub Certifies that Jordan Sample has successfully completed CSS", true)]
    [InlineData("Score 100%", false)]
    public void Ocr_noise_is_not_taken_for_text(string text, bool expected) => Assert.Equal(expected, PdfExtractor.LooksLikeText(text));

    [Fact]
    public async Task A_pdf_that_failed_before_is_indexed_once_it_can_be_read_although_the_file_did_not_change()
    {
        var ocr = new ScriptedOcr(CertText) { Enabled = false };
        var env = new TestEnv(ocr: ocr);
        _envs.Add(env);
        var pdf = ImageOnlyPdf(Path.Combine(env.Vault, "Certifications", "API Design Foundations.pdf"));
        var pipeline = env.Get<IngestionPipeline>();

        await pipeline.ScanAsync(default);
        Assert.Equal(SourceStatus.Failed, Source(env, pdf).Status);

        ocr.Enabled = true; // OCR becomes available (language pack installed, or the upgrade that added page OCR)
        await pipeline.ScanAsync(default);
        var src = Source(env, pdf);
        Assert.NotEqual(SourceStatus.Failed, src.Status);
        Assert.True(env.Get<Store>().Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", src.Id)) > 0);
    }

    [Fact] // Found on the rehearsal copy: seven identical help.pdf copies that had failed were each indexed on retry.
    public async Task Identical_copies_that_failed_before_are_linked_not_indexed_twice_once_they_can_be_read()
    {
        var ocr = new ScriptedOcr(CertText) { Enabled = false };
        var env = new TestEnv(ocr: ocr);
        _envs.Add(env);
        var a = ImageOnlyPdf(Path.Combine(env.Vault, "Certifications", "A", "cert.pdf"));
        var b = Path.Combine(env.Vault, "Certifications", "B", "cert.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(b)!);
        File.Copy(a, b);
        var pipeline = env.Get<IngestionPipeline>();

        await pipeline.ScanAsync(default);
        Assert.Equal(SourceStatus.Failed, Source(env, a).Status);
        Assert.Equal(SourceStatus.Failed, Source(env, b).Status);

        ocr.Enabled = true;
        await pipeline.ScanAsync(default);
        var rows = new[] { Source(env, a), Source(env, b) };
        var linked = Assert.Single(rows, r => r.LinkedToSourceId is not null);
        var canonical = Assert.Single(rows, r => r.LinkedToSourceId is null);
        Assert.Equal(canonical.Id, linked.LinkedToSourceId);
        Assert.NotEqual(SourceStatus.Failed, canonical.Status);
        Assert.True(env.Get<Store>().Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", canonical.Id)) > 0);
        Assert.Equal(0, env.Get<Store>().Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", linked.Id)));
    }
}
