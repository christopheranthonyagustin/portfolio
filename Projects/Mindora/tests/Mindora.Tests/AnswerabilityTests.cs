using Mindora.Core.Model;
using Mindora.Core.Retrieval;

namespace Mindora.Tests;

/// <summary>The answerability probe recorded by the benchmark (measured only; it does not decide answers).</summary>
public class AnswerabilityTests
{
    private static RetrievedChunk Chunk(string text) => new() { ChunkId = 1, SourceId = 1, Text = text, Title = "cv", SourceUri = "file:cv.pdf", Kind = SourceKind.Document };

    private const string Record = "PERSONAL INFORMATION\nDate of Birth : 14 March 1987\nNationality : Examplish\nCity of Sampleton, Exampleland";

    [Theory]
    [InlineData("What is my birthday?")]
    [InlineData("Where do I live?")]
    [InlineData("What is my nationality?")]
    public void A_personal_field_counts_as_covered_by_its_record_label(string question) =>
        Assert.True(Answerability.Assess(question, [Chunk(Record)]).AllCovered);

    [Fact]
    public void A_topic_the_evidence_never_mentions_is_reported_missing()
    {
        var r = Answerability.Assess("What is my passport number?", [Chunk(Record)]);
        Assert.Contains("passport", r.Missing);
        Assert.True(r.Coverage < 1);
    }

    [Fact]
    public void Whole_words_only() =>
        Assert.Contains("date", Answerability.Assess("What date was it?", [Chunk("Performed website updates.")]).Missing);
}
