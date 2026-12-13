using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;
using Mindora.Infrastructure.Extraction;

namespace Mindora.Tests.Unit;

/// <summary>
/// Evaluation of 2026-12-08 on a filled-in job application form: the local model mixed the neighbouring employer's row
/// into an answer, gave up on long form pages and answered differently from run to run. Form fields are now read as
/// label/value records and answered deterministically. All names and values here are test data.
/// </summary>
public class FormRecordsTests
{
    private const string Doc = "file:projects/mindora/knowledge/evidence/attachments/chatgpt/test job application form_owner.pdf";

    private static RetrievedChunk Page(long id, int page, string text, long source = 50, string title = "TEST Job Application Form_Owner", SourceKind kind = SourceKind.Document, string uri = Doc) =>
        new() { ChunkId = id, SourceId = source, Page = page, Text = text, Title = $"{title} p.{page}", Kind = kind, SourceUri = uri, Score = 0.5, Status = EvidenceStatus.Unverified };

    private const string Page1 = """
        Highly Confidential
        JOB APPLICATION FORM
        TEST Data Analyst | 11/28/2026
        Position Applied For | Date Filed (MM/DD/YYYY)
        PERSONAL INFORMATION
        Last Name
        Tester
        ADDRESSES for the last 10 years
        Number / Street / Village
        1 Example Road
        Country | Postal Code | Years of Stay (MM/YYYY)
        Testland | 1000 | From 01/2025 | To Present
        Number / Street / Village
        22 Sample Street
        Country | Postal Code | Years of Stay (MM/YYYY)
        Islandia | 2000 | From 12/2021 | To 12/2024
        Number / Street / Village
        33 Demo Crescent
        Country | Postal Code | Years of Stay (MM/YYYY)
        Islandia | 3000 | From 02/2014 | To 11/2021
        TEST Screening Inc.
        """;

    // Two employers on one page, the second column read after the first (as the PDF extractor writes it).
    private const string Page4 = """
        Highly Confidential
        Name of Company | Contact No. | Employee ID No.
        Example Med TEST Inc. | +00-0000
        Status of Employment
        Regular | Contractual | Probationary
        Dates of Employment (MM/DD/YYYY)
        From 02/26/2025 | To 02/26/2026
        Supervisor’s Name
        Test Supervisor One
        Reason for Leaving
        Personal Health - minor surgery
        Job Responsibilities
        Department
        Contact No. | Best Time to Call
        Salary
        TST 100
        Led the planning, execution, and delivery of test projects for the example team.
        Name of Company | Contact No.
        Example Tech TEST Pte. Ltd.
        Status of Employment
        Regular | Contractual | Probationary
        Dates of Employment (MM/DD/YYYY)
        From 04/02/2015 | To 12/14/2024
        Supervisor’s Name
        Test Supervisor Two
        Reason for Leaving
        Company ceased operations due to liquidation
        Job Responsibilities
        Salary
        TST 200
        Managed end-to-end test project delivery and led the example engineering team.
        TEST Screening Inc.
        """;

    private const string Page3 = """
        Highly Confidential
        EMPLOYMENT HISTORY
        Name of Company
        Example Logistics TEST Pte Ltd
        Dates of Employment (MM/DD/YYYY)
        From 02/18/2025 | To 10/08/2026
        Supervisor’s Name
        Test Supervisor Zero
        Reason for Leaving
        End of part-time engagement.
        TEST Screening Inc.
        """;

    private const string Page5 = """
        Highly Confidential
        PROFESSIONAL REFERENCES
        Name | Contact No. | Other Contact No. / Email Address
        Referee Alpha | +00-1
        Employer | Job Title
        Example Med TEST Inc. | Shareholder
        Relation / Affiliation | Best Time to Call
        Former Company Executive
        Name
        Referee Beta
        Employer
        Example Tech TEST Pte. Ltd.
        Relation / Affiliation
        Former Company Executive
        Job Title
        CEO
        Best Time to Call
        CHARACTER/PERSONAL REFERENCES
        Name | Contact No. | Other Contact No. / Email Address
        Friend Gamma | +00-2
        Relation / Affiliation | Best Time to Call
        Friend
        TEST Screening Inc.
        """;

    private static List<RetrievedChunk> Form() => [Page(4, 4, Page4), Page(1, 1, Page1), Page(3, 3, Page3), Page(5, 5, Page5)];

    [Fact]
    public void The_reason_for_leaving_comes_from_the_employer_the_question_names_not_the_row_beside_it()
    {
        var a = FormRecords.TryAnswer("Why did I leave Example Tech TEST?", Form())!.Value.Text;
        Assert.Contains("Reason for Leaving at Example Tech TEST Pte. Ltd.: Company ceased operations due to liquidation [1]", a);
        Assert.DoesNotContain("surgery", a);
        var b = FormRecords.TryAnswer("What reason for leaving did I give for Example Med on my job application?", Form())!.Value.Text;
        Assert.Contains("Personal Health - minor surgery [1]", b);
    }

    [Fact]
    public void A_value_printed_above_its_label_and_a_field_alone_on_its_line_are_read()
    {
        Assert.Contains("Position Applied For: TEST Data Analyst [2]", FormRecords.TryAnswer("Which role is written on my job application?", Form())!.Value.Text);
        Assert.Contains("Supervisor’s Name at Example Logistics TEST Pte Ltd: Test Supervisor Zero [3]", FormRecords.TryAnswer("Who did I report to at Example Logistics?", Form())!.Value.Text);
        Assert.Contains("from 04/02/2015 to 12/14/2024 [1]", FormRecords.TryAnswer("From when to when did I work for Example Tech?", Form())!.Value.Text);
    }

    [Fact]
    public void Printed_choices_nobody_marked_are_not_an_answer()
    {
        var records = FormRecords.Read(Form());
        Assert.All(records.Where(r => r.Kind == "employment"), r => Assert.Null(r.Field("status of employment")));
        Assert.Equal(3, records.Count(r => r.Kind == "employment"));
    }

    [Fact]
    public void References_are_listed_as_records_and_professional_ones_only_when_asked()
    {
        var a = FormRecords.TryAnswer("Who are the professional references in my job application form?", Form())!.Value.Text;
        Assert.Contains("- Referee Alpha (Example Med TEST Inc., Shareholder, Former Company Executive) [4]", a);
        Assert.Contains("- Referee Beta (Example Tech TEST Pte. Ltd., CEO, Former Company Executive) [4]", a);
        Assert.DoesNotContain("Friend Gamma", a);
    }

    [Fact]
    public void Addresses_are_listed_with_their_periods_and_filtered_by_the_country_named()
    {
        var a = FormRecords.TryAnswer("Which Islandia addresses did I list and for which periods?", Form())!.Value.Text;
        Assert.Contains("- 22 Sample Street (Islandia, 2000, from 12/2021 to 12/2024) [2]", a);
        Assert.Contains("- 33 Demo Crescent (Islandia, 3000, from 02/2014 to 11/2021) [2]", a);
        Assert.DoesNotContain("Example Road", a);
    }

    [Fact]
    public void Overlapping_employment_is_flagged_with_both_records_cited_and_kept()
    {
        var (text, flags) = FormRecords.TryAnswer("Do my employment dates at Example Logistics and Example Med overlap?", Form())!.Value;
        Assert.Contains("Example Logistics TEST Pte Ltd: from 02/18/2025 to 10/08/2026 [3]", text);
        Assert.Contains("Example Med TEST Inc.: from 02/26/2025 to 02/26/2026 [1]", text);
        Assert.Contains("Yes, these periods overlap", text);
        Assert.Contains("from 02/26/2025 to 02/26/2026", text);
        Assert.Contains("neither is changed or reconciled", text);
        Assert.Single(flags);
        var none = FormRecords.TryAnswer("Do my employment dates at Example Tech and Example Med overlap?", Form())!.Value;
        Assert.Contains("do not overlap", none.Text);
        Assert.Empty(none.Flags);
    }

    [Fact]
    public void Another_documents_dates_for_the_same_employer_are_compared_agreement_said_and_a_difference_flagged()
    {
        var cvAgrees = Page(9, 2, "DATA LEAD EXAMPLE TECH TEST PTE. LTD. | Islandia November 2021 - December 2024 | Permanent\nENGINEER EXAMPLE TECH TEST PTE. LTD. | Islandia April 2015 - October 2021",
            source: 60, title: "TEST CV.pdf", uri: "file:test cv.pdf");
        var (agree, noFlags) = FormRecords.TryAnswer("What was my employment period at Example Tech?", [.. Form(), cvAgrees])!.Value;
        Assert.Contains("TEST CV.pdf gives April 2015 - October 2021 and November 2021 - December 2024 for Example Tech TEST Pte. Ltd. [5]", agree);
        Assert.Contains("the documents agree", agree);
        Assert.Empty(noFlags);

        var cvDiffers = cvAgrees with { Text = "ENGINEER EXAMPLE TECH TEST PTE. LTD. | Islandia April 2016 - October 2021" };
        var (differ, flags) = FormRecords.TryAnswer("What was my employment period at Example Tech?", [.. Form(), cvDiffers])!.Value;
        Assert.Contains("from 04/02/2015 to 12/14/2024 [1]", differ);
        Assert.Contains("Flagged: TEST CV.pdf gives April 2016 - October 2021", differ);
        Assert.Contains("Both are kept as stated", differ);
        Assert.Single(flags);
    }

    [Fact]
    public void A_question_the_form_does_not_hold_goes_to_the_normal_answer_path()
    {
        Assert.Null(FormRecords.TryAnswer("Which background checks did I authorize?", Form()));
        Assert.Null(FormRecords.TryAnswer("What was my salary?", Form()));   // three employers and none named: not guessed
        Assert.Null(FormRecords.TryAnswer("Why did I leave Example Tech?", [Page(9, 1, "I left Example Tech TEST in 2024.", kind: SourceKind.VaultNote)]));
    }

    [Fact]
    public async Task The_engine_answers_form_fields_without_the_model_and_the_same_way_every_time()
    {
        var calls = 0;
        var chat = new FakeChat((_, _) => { calls++; return "INSUFFICIENT EVIDENCE"; });
        var engine = new QueryEngine(new ScriptedRetriever(_ => Form()), chat, new RetrievalOptions(), new AgenticOptions());
        var a = await engine.AskAsync("Why did I leave Example Tech TEST?", default, RetrievalStrategy.Hybrid);
        var b = await engine.AskAsync("Why did I leave Example Tech TEST?", default, RetrievalStrategy.Hybrid);
        Assert.Equal("form-fields", a.Generator);
        Assert.Equal(a.Text, b.Text);
        Assert.Contains("Company ceased operations due to liquidation", a.Text);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Retrieval_for_ai_clients_refills_after_leaving_chats_out_and_returns_the_form_passage_its_answer_cites()
    {
        var chats = Enumerable.Range(100, 12).Select(i => Page(i, 1, "Earlier chat about why I left Example Tech TEST.", source: i, kind: SourceKind.ConversationTurn, uri: $"conv:chatgpt:x:{i}:user") with { Score = 0.9 }).ToList();
        var big = Page(90, 1, new string('x', 5000), source: 90, title: "Long profile", kind: SourceKind.VaultNote, uri: "file:profile.md") with { Score = 0.8 };
        var engine = new QueryEngine(new ScriptedRetriever(_ => [.. chats, big, .. Form()]), null, new RetrievalOptions(), new AgenticOptions());
        var (context, form, _) = await engine.RetrieveAsync("Why did I leave Example Tech TEST?", 3000, default, c => c.Kind == SourceKind.ConversationTurn);
        Assert.DoesNotContain(context, c => c.Kind == SourceKind.ConversationTurn);
        Assert.Contains("Company ceased operations due to liquidation [chunk:4]", form!.Value.Text);
        Assert.Equal(4, context[0].ChunkId);   // the cited form page first, though a longer passage ranked above it
    }

    [Fact]
    public void A_long_form_page_split_into_chunks_keeps_its_line_breaks()
    {
        var page = string.Join('\n', Enumerable.Range(0, 120).Select(i => i % 2 == 0 ? "Reason for Leaving" : $"Value number {i}"));
        var pieces = new Chunker(500, 50).SplitToSize(page);
        Assert.True(pieces.Count > 1);
        Assert.All(pieces, p => Assert.StartsWith("Reason for Leaving\nValue number", p));
    }

    [Fact]
    public void A_long_answer_ending_just_before_the_next_column_stays_in_its_column()
    {
        static (string, double, double, double, double) W(string text, double left, double bottom) => (text, left, left + text.Length * 5, bottom, 10);
        // Label row with a wide gap, then an answer whose last word ends 5 points short of the next column, where word
        // spaces are 3 points: the answer and the salary beside it are two cells, read column by column.
        var answer = Enumerable.Range(0, 13).Select(k => W($"t{k:00}", 64 + 18 * k, 670)).ToList();
        var text = PdfExtractor.RebuildLines([
            W("Reason", 64, 700), W("for", 97, 700), W("Leaving", 115, 700), W("Salary", 300, 700),
            W("Job", 64, 685), W("Title", 85, 685), W("Department", 300, 685),
            .. answer, W("TST", 300, 670), W("200", 318, 670),
        ]);
        Assert.Equal("Reason for Leaving | Salary\nJob Title | Department\nt00 t01 t02 t03 t04 t05 t06 t07 t08 t09 t10 t11 t12 | TST 200", text);
    }
}
