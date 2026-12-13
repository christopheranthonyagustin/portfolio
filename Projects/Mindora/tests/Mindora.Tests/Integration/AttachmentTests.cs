using Mindora.Core.Obsidian;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using UglyToad.PdfPig.Writer;

namespace Mindora.Tests.Integration;

/// <summary>A file uploaded in a chat, supplied by the owner and linked to the conversation; an offer letter read by rules. Synthetic data.</summary>
public class AttachmentTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    /// <summary>A one-page TEST offer letter with a two-column benefits table, like a real offer letter's layout.</summary>
    internal static string OfferPdf(string dir)
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        var page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        void At(double x, double y, string text, double size = 11) => page.AddText(text, size, new UglyToad.PdfPig.Core.PdfPoint(x, y), font);
        At(50, 780, "November 20, 2026");
        At(50, 750, "Dear Ms. Tester,");
        At(50, 730, "We are pleased to confirm our offer of employment to you with Example Shipping TEST Ltd. under the following terms:");
        At(50, 705, "Basic Salary"); At(200, 705, ": TEST-SALARY monthly, subject to tax");
        At(50, 690, "Position"); At(200, 690, ": Warehouse Systems Analyst");
        At(50, 675, "Employment Status"); At(200, 675, ": Probationary");
        At(50, 645, "Benefits upon hiring"); At(320, 645, "Benefits upon regularization");
        At(50, 630, "• Rice Subsidy, pro-"); At(320, 630, "• Leave Benefits");
        At(58, 615, "rated on 1"); At(110, 619, "st", 7); At(122, 615, "year"); At(320, 615, "- Bereavement Leave");
        At(50, 600, "• Medical Benefits"); At(320, 600, "• Variable Pay");
        At(50, 585, "- HMO Coverage for the principal"); At(320, 585, "- Performance Bonus");
        At(50, 550, "*This offer of employment with Example Shipping TEST Ltd. is subject to clearance of your background checks.");
        At(50, 520, "Accepted by:"); At(50, 505, "Test Person"); At(50, 490, "11/21/2026");
        var path = Path.Combine(dir, "TEST Offer letter.pdf");
        File.WriteAllBytes(path, b.Build());
        return path;
    }

    [Fact]
    public async Task An_uploaded_offer_letter_is_kept_as_a_copy_linked_to_the_chat_and_read_into_an_employment_note()
    {
        var outside = Path.Combine(_env.Root, "downloads");
        Directory.CreateDirectory(outside);
        var original = OfferPdf(outside);
        var before = File.ReadAllBytes(original);

        var r = await _env.Get<Attachments>().ImportAsync(original, "chatgpt", "test-conv-1", employmentOffer: true, default);

        Assert.Null(r.Error);
        Assert.Equal("copied", r.Outcome);
        Assert.Equal(before, File.ReadAllBytes(original));                                   // the original is only read
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_env.Vault, r.FilePath!)));      // the copy is byte for byte
        Assert.EndsWith("/Evidence/Attachments/chatgpt/TEST Offer letter.pdf", r.FilePath);
        var att = ObsidianParser.Parse(File.ReadAllText(Path.Combine(_env.Vault, r.NotePath!)));
        Assert.StartsWith("attachment:chatgpt:test-conv-1:", att.MindoraId);

        var note = File.ReadAllText(Path.Combine(_env.Vault, r.OfferNotePath!)).Replace("\r\n", "\n");
        Assert.EndsWith("/Employment/2026-11-20 Offer - Example Shipping TEST Ltd.md", r.OfferNotePath);
        Assert.Contains("- **Employer**: Example Shipping TEST Ltd.", note);
        Assert.Contains("- **Position**: Warehouse Systems Analyst", note);
        Assert.Contains("- **Basic salary**: TEST-SALARY monthly, subject to tax", note);
        Assert.Contains("- **Employment status**: Probationary", note);
        Assert.Contains("with the date 11/21/2026", note);
        // The two columns stay apart; a wrapped cell and a superscript are joined.
        string Section(string h) { var i = note.IndexOf(h, StringComparison.Ordinal); return i < 0 ? "(missing)" : note[i..note.IndexOf("\n## ", i + 3, StringComparison.Ordinal)]; }
        Assert.Equal("## Benefits upon hiring\n\n- Rice Subsidy, pro-rated on 1st year\n- Medical Benefits\n  - HMO Coverage for the principal\n", Section("## Benefits upon hiring"));
        Assert.Equal("## Benefits upon regularization\n\n- Leave Benefits\n  - Bereavement Leave\n- Variable Pay\n  - Performance Bonus\n", Section("## Benefits upon regularization"));
        Assert.Contains("- This offer of employment with Example Shipping TEST Ltd. is subject to clearance of your background checks.", note);
        Assert.Contains("source_conversation: \"chatgpt:test-conv-1\"", note);
        Assert.Contains("verification: \"unverified\"", note);

        // The copy, the attachment note and the employment note are all indexed by the one pipeline.
        var store = _env.Get<Store>();
        Assert.Equal(3, store.ListSources().Count(s => s.Path is { } p && (p.Contains("Attachments") || p.Contains("Employment")) && s.Status != Mindora.Core.Model.SourceStatus.Skipped));

        // The extracted text is readable next to the file, page by page, and is not indexed a second time.
        Assert.EndsWith("/Evidence/Attachments/chatgpt/TEST Offer letter - text.md", r.TextNotePath);
        var text = File.ReadAllText(Path.Combine(_env.Vault, r.TextNotePath!)).Replace("\r\n", "\n");
        Assert.Contains("## Page 1", text);
        Assert.Contains("Bereavement Leave", text);
        Assert.Contains($"**Extracted text**: [[{r.TextNotePath![..^3]}]]", File.ReadAllText(Path.Combine(_env.Vault, r.NotePath!)));
        Assert.Equal(Mindora.Core.Model.SourceStatus.Skipped, store.ListSources().Single(s => s.Path is { } p && p.EndsWith("TEST Offer letter - text.md")).Status);

        // The same file again is reused, never copied twice or overwritten.
        var again = await _env.Get<Attachments>().ImportAsync(original, "chatgpt", "test-conv-1", employmentOffer: true, default);
        Assert.Equal(("reused", r.FilePath), (again.Outcome, again.FilePath));
    }

    [Fact]
    public async Task A_file_whose_chat_is_known_only_by_a_share_link_keeps_the_link_and_says_the_chat_is_not_verified()
    {
        var outside = Path.Combine(_env.Root, "downloads2");
        Directory.CreateDirectory(outside);
        var r = await _env.Get<Attachments>().ImportAsync(OfferPdf(outside), "chatgpt", null, employmentOffer: true, default, sourceUrl: "https://chatgpt.com/share/test-share-1");
        Assert.Null(r.Error);
        var att = File.ReadAllText(Path.Combine(_env.Vault, r.NotePath!));
        Assert.Contains("source_url: \"https://chatgpt.com/share/test-share-1\"", att);
        Assert.Contains("**Conversation**: not verified (source: https://chatgpt.com/share/test-share-1)", att);
        var note = File.ReadAllText(Path.Combine(_env.Vault, r.OfferNotePath!));
        Assert.DoesNotContain("source_conversation:", note);
        Assert.Contains("source_url: \"https://chatgpt.com/share/test-share-1\"", note);
        Assert.Contains("**Source conversation**: not verified (source: https://chatgpt.com/share/test-share-1)", note);
    }
}
