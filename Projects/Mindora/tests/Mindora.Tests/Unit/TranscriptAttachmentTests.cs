using Mindora.Infrastructure.Conversations;

namespace Mindora.Tests.Unit;

/// <summary>A chat's transcript lists the files Mindora received for it, so the file and its text are found from the chat.</summary>
public class TranscriptAttachmentTests
{
    private static readonly List<CaptureService.TurnRow> Turns =
    [
        new(1, 0, "user", "TEST: just answer OK.", "2026-12-07T19:12:13Z", "https://chatgpt.com/c/test-1", "TEST chat", "[]", "[]", "[]", "[]", 1),
        new(2, 1, "assistant", "OK", "2026-12-07T19:12:18Z", "https://chatgpt.com/c/test-1", "TEST chat", "[]", "[]", "[]", "[]", 1)
    ];

    [Fact]
    public void Received_files_are_listed_with_their_notes_and_the_limitation_says_where_their_content_is()
    {
        var note = TranscriptPublisher.Build("chatgpt", "test-1", null, Turns, "TEST chat", "k",
            [("Knowledge/Evidence/Attachments/chatgpt/TEST form.pdf", "Knowledge/Evidence/Attachments/chatgpt/TEST form.md")]);
        Assert.Contains("## Attached files (content ingested)", note);
        Assert.Contains("- [[Knowledge/Evidence/Attachments/chatgpt/TEST form.pdf]] · note [[Knowledge/Evidence/Attachments/chatgpt/TEST form]] · text extracted and indexed", note);
        Assert.Contains("1 attached file(s) were received separately", note);
        Assert.DoesNotContain("the content of files, images and videos are not included", note);
    }

    [Fact]
    public void Without_received_files_the_transcript_is_unchanged()
    {
        var note = TranscriptPublisher.Build("chatgpt", "test-1", null, Turns, "TEST chat", "k");
        Assert.DoesNotContain("Attached files", note);
        Assert.Contains("the content of files, images and videos are not included", note);
    }
}
