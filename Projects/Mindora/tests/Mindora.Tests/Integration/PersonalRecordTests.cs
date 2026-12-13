using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.Tests.Integration;

/// <summary>
/// Regression for the CV defect found on the real vault (2026-12-06): the owner's date of birth and city were extracted,
/// chunked and indexed (lexical rank 1), yet "what is my birthday" answered that the vault had no such information.
/// Root causes: the generator read "my" as an unknown person; "birthday"/"address" do not occur in a CV ("Date of Birth",
/// a city in the header); the extractive fallback dropped short "Label : value" lines and matched "date" inside "updates".
/// All personal details below are synthetic.
/// </summary>
public class PersonalRecordTests : IDisposable
{
    private const string Owner = "Jordan Q. Sample";
    private const string OwnerDob = "14 March 1987";
    private const string OtherDob = "2 August 1995";
    private readonly List<TestEnv> _envs = [];
    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    private static string Experience(int n) => string.Join("\n", Enumerable.Range(1, n).Select(i =>
        $"- Performed website enhancements, content updates, troubleshooting and issue resolution for client {i}."));

    /// <summary>A CV laid out like the real one: name and city on top, a long experience page, personal details last.</summary>
    private static string Cv(string dir, string name, string city, string dob)
    {
        Directory.CreateDirectory(dir);
        var made = DocFixtures.Pdf(dir,
            $"{name.ToUpperInvariant()}\nCity of {city}, Northshire, Exampleland  {name.Split(' ')[0].ToLowerInvariant()}@example.test\nSUMMARY: Project manager with twelve years of delivery experience.",
            "PROFESSIONAL EXPERIENCE\n" + Experience(14),
            "EDUCATION\nBACHELOR OF SCIENCE IN INFORMATION TECHNOLOGY\nLANGUAGE\n- English (Fluent)\nPERSONAL INFORMATION\nDate of Birth : " + dob + "\nNationality : Examplish");
        return made;
    }

    private async Task<TestEnv> Vault(string? ownerName = null, Func<string, string, string>? chat = null, bool otherCvAtRoot = false, bool extraNotes = false)
    {
        var env = new TestEnv(c => { if (ownerName is not null) c["Mindora:Retrieval:OwnerName"] = ownerName; if (chat is not null) c["Mindora:Ollama:ChatModel"] = "fake-chat"; },
            chat is null ? null : new FakeChat(chat));
        _envs.Add(env);
        var own = Cv(Path.Combine(env.Root, "own"), Owner, "Riverton", OwnerDob);
        File.Copy(own, Path.Combine(env.Vault, "Jordan_Sample_CV_2026.pdf"));
        // Someone else's CV: a client's portfolio site inside a project folder (or, for the owner-name test, at the root).
        var other = Cv(Path.Combine(env.Root, "other"), "Alex Other", "Lakeside", OtherDob);
        var otherRel = otherCvAtRoot ? "Alex_Other_CV.pdf" : Path.Combine("Projects", "client-site", "public", "Alex_Other_CV.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(env.Vault, otherRel))!);
        File.Copy(other, Path.Combine(env.Vault, otherRel));
        env.WriteNote("Projects/Tracker/docs/dashboard.md", "# Dashboard\n\nThe dashboard shows each device's current location data: last reported date, latitude, longitude, speed and street address.");
        if (extraNotes)
        {
            env.WriteNote("Projects/Mindora/docs/audits/report.md", "# Audit\n\n- A small fixed vocabulary maps personal-field questions to record labels (birthday to date of birth; residential address to address, residence, city, location).\n- The user's birthday and residential address already exist in the CV, but the assistant reported that these details were absent.");
            env.WriteNote("Learning/Testing chat.md", "# Testing chat\n\nYou: what is my residential address and birthday?\nAssistant: The residential address and the date of birth listed in your CV already exist in the vault.");
        }
        await env.Get<IngestionPipeline>().ScanAsync(default);
        await env.Get<VectorIndexer>().IndexPendingAsync(default);
        return env;
    }

    [Theory]
    [InlineData("What is my birthday?")]
    [InlineData("What is my date of birth?")]
    [InlineData("When was I born?")]
    public async Task The_owners_date_of_birth_is_answered_from_their_own_cv(string question)
    {
        var env = await Vault();
        var a = await env.Get<QueryEngine>().AskAsync(question, default);
        Assert.False(a.InsufficientEvidence, a.Text);
        Assert.Contains(OwnerDob, a.Text);
        Assert.True(!a.Text.Contains(OtherDob), a.Text + " || " + string.Join(" | ", a.Trace) + " || " + string.Join(" ; ", a.Citations.Select(c => c.SourceUri)));
        Assert.Contains(a.Citations, c => c.SourceUri.Contains("jordan_sample_cv", StringComparison.OrdinalIgnoreCase));
    }

    [Theory] // Real vault, 2026-12-06: test reports and an AI conversation about the CV crowded the CV out of the answer.
    [InlineData("What is my residential address?")]
    [InlineData("What address is listed in my CV?")]
    [InlineData("What is my birthday?")]
    public async Task Notes_that_talk_about_the_cv_are_not_cited_in_place_of_the_cv(string question)
    {
        var env = await Vault(extraNotes: true);
        var a = await env.Get<QueryEngine>().AskAsync(question, default);
        Assert.False(a.InsufficientEvidence, a.Text);
        Assert.NotEmpty(a.Citations);
        Assert.All(a.Citations, c => Assert.Contains("jordan_sample_cv", c.SourceUri, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("already exist", a.Text);
        Assert.DoesNotContain("vocabulary", a.Text);
    }

    [Fact]
    public async Task With_an_owner_name_another_persons_cv_is_not_taken_as_yours_even_at_the_vault_root()
    {
        var env = await Vault(ownerName: Owner, otherCvAtRoot: true);
        var records = env.Get<Store>().PersonalRecordSources(Owner);
        var titles = records.Select(id => env.Get<Store>().GetSource(id)!.Identity).ToList();
        Assert.Contains(titles, t => t.Contains("jordan_sample_cv"));
        Assert.DoesNotContain(titles, t => t.Contains("alex_other_cv"));
        var a = await env.Get<QueryEngine>().AskAsync("What is my birthday?", default);
        Assert.Contains(OwnerDob, a.Text);
        Assert.True(!a.Text.Contains(OtherDob), a.Text + " || " + string.Join(" | ", a.Trace) + " || " + string.Join(" ; ", a.Citations.Select(c => c.SourceUri)));
    }

    [Fact]
    public async Task An_address_question_finds_the_city_on_the_owners_cv_not_a_manual_that_mentions_addresses()
    {
        var env = await Vault();
        var trace = await env.Get<HybridRetriever>().TraceAsync("What is my residential address?", RetrievalMode.HybridRerank, default);
        Assert.Contains("jordan_sample_cv", trace.Ranked[0].SourceUri, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("City of Riverton", trace.Ranked[0].Text);
    }

    [Fact]
    public async Task The_generator_is_told_that_my_means_the_owner_and_an_echoed_header_is_not_an_answer()
    {
        string? system = null;
        var env = await Vault(chat: (sys, prompt) =>
        {
            if (!sys.StartsWith(QueryEngine.OwnerContext, StringComparison.Ordinal)) return "";
            system = sys;
            return "[1] (Jordan_Sample_CV_2026, p.3)"; // what llama3.2:3b produced once on the real vault
        });
        var a = await env.Get<QueryEngine>().AskAsync("What is my birthday?", default);
        Assert.True(system is not null, string.Join(" | ", a.Trace));
        Assert.Contains("first person", system);
        // Since the fail-closed grounding change (2026-12-11) the echoed header is rejected and the answer is the quoted
        // excerpt, labelled unverified: the echo is still never accepted as the answer.
        Assert.Equal("extractive-unverified", a.Generator);
        Assert.DoesNotContain("[1] (Jordan_Sample_CV_2026, p.3)", a.Text);
        Assert.Contains(OwnerDob, a.Text);
    }

    [Fact]
    public void Extractive_answers_keep_short_label_value_lines_and_match_whole_words_only()
    {
        RetrievedChunk Chunk(string text, double score) => new() { ChunkId = 1, SourceId = 1, Text = text, Title = "cv", SourceUri = "file:cv.pdf", Score = score, Kind = SourceKind.Document };
        var text = "- Performed website enhancements, content updates, troubleshooting and issue resolution.\nPERSONAL INFORMATION\nDate of Birth : " + OwnerDob + "\nNationality : Examplish";
        var answer = QueryEngine.Extractive("What is my date of birth?", [Chunk(text, 0.6)], null);
        var first = answer.Split('\n')[1];
        Assert.Contains("Date of Birth", first);
        Assert.Contains(OwnerDob, first);
        Assert.DoesNotContain("website enhancements", answer); // unrelated lines from the same chunk are not quoted
    }

    [Theory]
    [InlineData("what is my birthday", true, "date of birth")]
    [InlineData("where do I live", true, "city")]
    [InlineData("what is my residential address", true, "residence")]
    [InlineData("what is the birthday paradox", false, "date of birth")] // a field word, but not about the owner
    [InlineData("how does the worker start", false, null)]
    public void Personal_field_questions_are_recognised_and_expanded(string q, bool personal, string? added)
    {
        Assert.Equal(personal, PersonalVocabulary.IsPersonalField(q));
        if (added is not null) Assert.Contains(added, PersonalVocabulary.Expand(q));
        else Assert.Equal(q, PersonalVocabulary.Expand(q));
    }
}
