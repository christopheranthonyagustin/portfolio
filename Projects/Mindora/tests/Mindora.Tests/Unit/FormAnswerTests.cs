using Mindora.Core.Model;
using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

/// <summary>Evaluation of 2026-12-08 on a filled-in job application form: answers mixed neighbouring records and chats outranked the form.</summary>
public class FormAnswerTests
{
    private static RetrievedChunk Chunk(long id, string text, string title = "TEST Job Application Form_Owner p.4", SourceKind kind = SourceKind.Document, string uri = "file:projects/mindora/knowledge/evidence/attachments/chatgpt/test job application form_owner.pdf") =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title, Kind = kind, SourceUri = uri, Score = 0.5, Status = EvidenceStatus.Unverified };

    private const string Page4 = "Example Med TEST Inc. | +63-000\nFrom 02/26/2025 | To 02/26/2026\nReason for Leaving\nPersonal Health - minor surgery\n" +
                                 "Example Tech TEST Pte. Ltd.\nFrom 04/02/2015 | To 12/14/2024\nReason for Leaving\nCompany ceased operations due to liquidation";

    [Fact]
    public void A_label_is_answered_with_its_value_from_the_record_the_question_names()
    {
        var answer = QueryEngine.Extractive("Why did I leave Example Tech TEST?", [Chunk(1, Page4)], null);
        var first = answer.Split('\n')[1];
        Assert.Equal("- Reason for Leaving: Company ceased operations due to liquidation [1]", first);
    }

    [Fact]
    public void The_owners_attached_application_form_is_their_record_and_ranks_above_a_chat_about_it()
    {
        Assert.Equal(OwnerTopic.Records, OwnerQuestions.Topics("Who was my supervisor at Example Logistics?") & OwnerTopic.Records);
        Assert.True(OwnerQuestions.IsOwnersDocument("file:projects/mindora/knowledge/evidence/attachments/chatgpt/test job application form_owner.pdf"));
        Assert.False(OwnerQuestions.IsOwnersDocument("file:projects/client/docs/someone cv.pdf"));
        var form = Chunk(1, "Supervisor TEST Person", "TEST Job Application Form_Owner p.3");
        var chat = Chunk(2, "Supervisor: TEST Person", "TEST chat - response 3", SourceKind.ConversationTurn, "conv:chatgpt:x:3:assistant");
        chat.Score = 0.6;
        var ranked = OwnerQuestions.Reorder([chat, form], OwnerQuestions.Topics("Who was my supervisor at Example Logistics?"));
        Assert.Equal(1, ranked[0].ChunkId);
    }
}
