using Mindora.Core.Conversations;
using Mindora.Core.Obsidian;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Publishing;

namespace Mindora.Tests.Integration;

/// <summary>Phase 1 (reliable ingestion): F3 conversation ids, F4 version churn, F1+F2 evidence transcripts, attachment metadata.</summary>
public class Phase1IngestionTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private CaptureService Captures => _env.Get<CaptureService>();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', Path.DirectorySeparatorChar));

    private static CapturePayload Chat(string id, string url, params (int Index, string Role, string Text)[] turns) => new()
    {
        Provider = "chatgpt", ConversationId = id, Url = url, Title = "Local chat " + id, Browser = "test",
        Turns = turns.Select(t => new CapturedTurn { Index = t.Index, Role = t.Role, Text = t.Text }).ToList()
    };

    // ---------------------------------------------------------------- F3

    [Theory]
    [InlineData("https://chatgpt.com/c/local-chatgpt%3A93756d5b-ec75-4053-9d10-d45e81c567a0", "local-chatgpt:93756d5b-ec75-4053-9d10-d45e81c567a0")]
    [InlineData("https://chatgpt.com/c/local-chatgpt:841f5eb6", "local-chatgpt:841f5eb6")]
    [InlineData("https://chatgpt.com/c/6b13f23d-70ac-83ec-8ce4-47b3c7a00d57", "6b13f23d-70ac-83ec-8ce4-47b3c7a00d57")]
    [InlineData("https://chatgpt.com/g/g-abc-mygpt/c/abc-2", "abc-2")]
    [InlineData("https://chatgpt.com/uc/abc-3", "abc-3")]
    [InlineData("https://chatgpt.com/", null)]
    [InlineData("https://chatgpt.com/c/abc%20def", null)]
    public void F3_chatgpt_ids_are_read_whole_from_the_address(string url, string? expected) =>
        Assert.Equal(expected, ConversationIds.FromUrl("chatgpt", url));

    [Fact]
    public void F3_claude_and_gemini_ids_are_read_from_chat_and_project_addresses()
    {
        Assert.Equal("abc-123", ConversationIds.FromUrl("claude", "https://claude.ai/project/0199/chat/abc-123"));
        Assert.Equal("abc-123", ConversationIds.FromUrl("claude", "https://claude.ai/chat/abc-123"));
        Assert.Equal("f00ba4", ConversationIds.FromUrl("gemini", "https://gemini.google.com/app/f00ba4"));
    }

    [Fact]
    public void F3_receiver_accepts_full_local_chat_ids_and_keeps_two_chats_apart()
    {
        var a = Captures.Receive(Chat("local-chatgpt:aaaa-1", "https://chatgpt.com/c/local-chatgpt%3Aaaaa-1", (0, "user", "first chat question"), (1, "assistant", "first chat answer")));
        var b = Captures.Receive(Chat("local-chatgpt:bbbb-2", "https://chatgpt.com/c/local-chatgpt%3Abbbb-2", (0, "user", "second chat question"), (1, "assistant", "second chat answer")));
        Assert.Null(a.Error);
        Assert.Equal(2, a.Stored);
        Assert.Equal(2, b.Stored);
        Assert.Equal(0, b.Revised); // nothing of chat A was overwritten as a "revision"
        Assert.Equal("first chat answer", Captures.CurrentTurns("chatgpt", "local-chatgpt:aaaa-1").Single(t => t.Role == "assistant").Text);
        Assert.Equal("second chat answer", Captures.CurrentTurns("chatgpt", "local-chatgpt:bbbb-2").Single(t => t.Role == "assistant").Text);
    }

    [Fact]
    public void F3_repair_dry_run_reports_the_split_and_changes_nothing()
    {
        SeedMergedLocalChats();
        using (var c = _env.Get<Store>().Db.Open()) Assert.Equal(2, Db.Scalar<int>(c, "SELECT COUNT(*) FROM captures WHERE conversation_id='local-chatgpt' AND superseded_by IS NOT NULL"));
        var plans = _env.Get<ConversationRepair>().Plan();
        var p = Assert.Single(plans);
        Assert.Equal("local-chatgpt", p.ConversationId);
        Assert.Equal(["local-chatgpt:aaaa-1", "local-chatgpt:bbbb-2"], p.Targets.Select(t => t.ConversationId));
        Assert.Equal([2, 2], p.Targets.Select(t => t.Captures));
        Assert.Single(p.Unresolved);
        using var c2 = _env.Get<Store>().Db.Open();
        Assert.Equal(5, Db.Scalar<int>(c2, "SELECT COUNT(*) FROM captures WHERE conversation_id='local-chatgpt'"));
        Assert.Equal(1, Db.Scalar<int>(c2, "SELECT COUNT(*) FROM conversations"));
    }

    [Fact]
    public void F3_repair_apply_splits_the_merged_conversation_and_rebuilds_versions()
    {
        SeedMergedLocalChats();
        var repair = _env.Get<ConversationRepair>();
        var made = repair.Apply(repair.Plan());
        Assert.Equal(2, made.Count);

        var a = Captures.CurrentTurns("chatgpt", "local-chatgpt:aaaa-1");
        var b = Captures.CurrentTurns("chatgpt", "local-chatgpt:bbbb-2");
        Assert.Equal(["first chat question", "first chat answer"], a.Select(t => t.Text));
        Assert.Equal(["second chat question", "second chat answer"], b.Select(t => t.Text));
        Assert.All(a.Concat(b), t => Assert.Equal(1, t.Version));
        // The capture without a page address stays where it was, so nothing is guessed.
        Assert.Single(Captures.CurrentTurns("chatgpt", "local-chatgpt"));
        Assert.Empty(repair.Plan()); // idempotent

        // The settle job publishes each real chat with its own transcript.
        var pub = _env.Get<ConversationPublisher>();
        var ra = pub.Publish("chatgpt", "local-chatgpt:aaaa-1").Transcript!;
        var rb = pub.Publish("chatgpt", "local-chatgpt:bbbb-2").Transcript!;
        Assert.NotEqual(ra.NotePath, rb.NotePath);
        Assert.DoesNotContain("second chat", File.ReadAllText(V(ra.NotePath!)));
    }

    /// <summary>The F3 bug as it was stored: two local chats under "local-chatgpt", plus one capture with no usable address.</summary>
    private void SeedMergedLocalChats()
    {
        Captures.Receive(Chat("local-chatgpt", "https://chatgpt.com/c/local-chatgpt%3Aaaaa-1", (0, "user", "first chat question"), (1, "assistant", "first chat answer")));
        Captures.Receive(Chat("local-chatgpt", "https://chatgpt.com/c/local-chatgpt%3Abbbb-2", (0, "user", "second chat question"), (1, "assistant", "second chat answer")));
        Captures.Receive(Chat("local-chatgpt", "https://chatgpt.com/", (5, "user", "turn from a page without an id")));
    }

    // ---------------------------------------------------------------- F4

    [Fact]
    public void F4_interface_text_changes_do_not_create_new_turn_versions()
    {
        CapturePayload Claude(string answer) => new()
        {
            Provider = "claude", ConversationId = "bb14", Url = "https://claude.ai/chat/bb14", Title = "Name question",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "what is my name?" }, new CapturedTurn { Index = 1, Role = "assistant", Text = answer }]
        };
        Captures.Receive(Claude("You haven’t told me your name yet. What should I call you?\n\njust nowjust now"));
        for (var m = 1; m <= 68; m++)
        {
            var r = Captures.Receive(Claude($"You haven’t told me your name yet. What should I call you?\n\n{m} minute{(m == 1 ? "" : "s")} ago{m} minute{(m == 1 ? "" : "s")} ago\nCopy\nRetry"));
            Assert.Equal(0, r.Stored);
        }
        using (var c = _env.Get<Store>().Db.Open())
            Assert.Equal(1, Db.Scalar<int>(c, "SELECT COUNT(*) FROM captures WHERE role='assistant'"));
        Assert.Equal("You haven’t told me your name yet. What should I call you?", Captures.CurrentTurns("claude", "bb14").Single(t => t.Role == "assistant").Text);

        // A real change of the answer is still a new version.
        var changed = Captures.Receive(Claude("Your name is Sam.\n\njust now"));
        Assert.Equal(1, changed.Revised);
    }

    [Fact]
    public void F4_normalization_removes_only_edge_interface_lines()
    {
        Assert.Equal("Answer.", TurnText.Normalize("Answer.\n\n2 hours ago2 hours ago"));
        Assert.Equal("I left 2 minutes ago.", TurnText.Normalize("I left 2 minutes ago."));
        Assert.Equal("a\nCopy\nb", TurnText.Normalize("a\nCopy\nb"));
    }

    [Fact]
    public void Gemini_speaker_label_is_removed_from_the_first_line_only()
    {
        Assert.Equal("In SQLite, what does WITHOUT ROWID change?",
            TurnText.Normalize("##### You said In SQLite, what does WITHOUT ROWID change about how…\n\nIn SQLite, what does WITHOUT ROWID change?"));
        Assert.Equal("Answer.", TurnText.Normalize("Gemini said\nAnswer."));
        Assert.Equal("Hi", TurnText.Normalize("You said:\nHi"));
        // A message that is only the label is left as it is; a label later in the text is message text.
        Assert.Equal("##### You said hello", TurnText.Normalize("##### You said hello"));
        Assert.Equal("a\n##### You said b\nc", TurnText.Normalize("a\n##### You said b\nc"));
        Assert.Equal("You said it was fine.\nI agree.", TurnText.Normalize("You said it was fine.\nI agree."));
    }

    [Fact]
    public void Gemini_rows_stored_with_the_label_are_kept_and_not_revised_by_a_clean_capture()
    {
        CapturePayload G(string user) => new()
        {
            Provider = "gemini", ConversationId = "g1", Url = "https://gemini.google.com/app/g1", Title = "SQLite",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = user }, new CapturedTurn { Index = 1, Role = "assistant", Text = "It stores rows by primary key." }]
        };
        Captures.Receive(G("What does WITHOUT ROWID change?"));
        // As stored by extension 1.1.1 and the receiver before this rule: the label is part of the raw text and its hash.
        var raw = "##### You said What does WITHOUT ROWID change?\n\nWhat does WITHOUT ROWID change?";
        using (var c = _env.Get<Store>().Db.Open())
            Db.Exec(c, "UPDATE captures SET text=$t, content_hash=$h WHERE role='user'", ("$t", raw), ("$h", Mindora.Core.Text.Fingerprints.ContentFingerprint(raw)));

        Assert.Equal(0, Captures.Receive(G("What does WITHOUT ROWID change?")).Stored);   // extension 1.1.2: no label
        Assert.Equal(0, Captures.Receive(G(raw)).Stored);                               // extension 1.1.1: label still sent
        using (var c = _env.Get<Store>().Db.Open())
        {
            Assert.Equal(1, Db.Scalar<int>(c, "SELECT COUNT(*) FROM captures WHERE role='user'"));
            Assert.Equal(raw, Db.Scalar<string>(c, "SELECT text FROM captures WHERE role='user'"));   // raw capture untouched
        }
        Assert.Equal(1, Captures.Receive(G("A different question?")).Revised);
    }

    // ---------------------------------------------------------------- attachments and media

    [Fact]
    public void Media_references_are_stored_and_a_late_reference_does_not_create_a_version()
    {
        var p = Chat("m-1", "https://chatgpt.com/c/m-1", (0, "user", "What is in this picture?"), (1, "assistant", "A garden plan."));
        Captures.Receive(p);
        var withMedia = p with
        {
            Turns = [p.Turns[0] with { Media = [new MediaRef("image", "garden.png", "https://files.example/garden.png"), new MediaRef("youtube", "Planting", "https://youtu.be/xyz")] }, p.Turns[1]]
        };
        var r = Captures.Receive(withMedia);
        Assert.Equal(0, r.Stored);
        var user = Captures.CurrentTurns("chatgpt", "m-1").Single(t => t.Role == "user");
        Assert.Equal(1, user.Version);
        Assert.Contains("garden.png", user.MediaJson);
        Assert.Contains("youtu.be", user.MediaJson);
    }

    [Fact]
    public void Old_payloads_without_media_are_still_accepted() =>
        Assert.Null(CaptureValidation.Validate(Chat("x-1", "https://chatgpt.com/c/x-1", (0, "user", "hi"))));

    [Fact]
    public void Invalid_media_is_rejected()
    {
        var p = Chat("x-2", "https://chatgpt.com/c/x-2", (0, "user", "hi"));
        var bad = p with { Turns = [p.Turns[0] with { Media = [new MediaRef("script", "x", null)] }] };
        Assert.NotNull(CaptureValidation.Validate(bad));
    }

    // ---------------------------------------------------------------- F1 + F2 transcripts

    [Fact]
    public void F1_every_conversation_gets_a_full_transcript_even_a_short_one()
    {
        Captures.Receive(new CapturePayload
        {
            Provider = "gemini", ConversationId = "g-small", Url = "https://gemini.google.com/app/g-small", Title = "Name recall - Gemini",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "what is my name" }, new CapturedTurn { Index = 1, Role = "assistant", Text = "I don't know your name." }]
        });
        var r = _env.Get<ConversationPublisher>().Publish("gemini", "g-small");
        Assert.Equal(Core.Conversations.ArtifactKind.NotUseful, r.Kind);
        Assert.Equal("created", r.Transcript!.Outcome);
        Assert.Matches(@"^Knowledge/Evidence/Conversations/Gemini/\d{4}-\d{2}-\d{2} Name recall\.md$", r.Transcript.NotePath);
        var note = ObsidianParser.Parse(File.ReadAllText(V(r.Transcript.NotePath!)));
        Assert.Equal("conversation", note.Frontmatter["type"]);
        Assert.Equal("conversation:transcript:gemini:g-small", note.MindoraId);
        Assert.Equal("gemini", note.Frontmatter["provider"]);
        Assert.Equal("g-small", note.Frontmatter["conversation_id"]);
        Assert.Equal("https://gemini.google.com/app/g-small", note.Frontmatter["url"]);
        Assert.True(note.Frontmatter.ContainsKey("first_seen"));
        Assert.True(note.Frontmatter.ContainsKey("last_seen"));
        Assert.Equal("2", note.Frontmatter["turn_count"]?.ToString());
        Assert.True(note.Frontmatter.ContainsKey("limitations"));
        Assert.Contains("what is my name", note.Body);
        Assert.Contains("I don't know your name.", note.Body);
    }

    [Fact]
    public void F2_long_turns_are_not_truncated_and_media_is_listed_without_claiming_content()
    {
        var longText = string.Join("\n\n", Enumerable.Range(1, 400).Select(i => $"Paragraph {i}: durable queues keep jobs safe across restarts."));
        Assert.True(longText.Length > 20_000);
        Captures.Receive(new CapturePayload
        {
            Provider = "chatgpt", ConversationId = "long-1", Url = "https://chatgpt.com/c/long-1", Title = "Queue deep dive - ChatGPT",
            Turns =
            [
                new CapturedTurn { Index = 0, Role = "user", Text = "Explain durable queues in depth.", Attachments = [new AttachmentRef("design.pdf", "pdf", null)],
                    Media = [new MediaRef("file", "design.pdf", null), new MediaRef("image", "whiteboard", null, "image only visible inside the page (blob/data address); not captured")] },
                new CapturedTurn { Index = 1, Role = "assistant", Text = longText, Media = [new MediaRef("youtube", "Queues talk", "https://www.youtube.com/watch?v=q1"), new MediaRef("link", "SQLite", "https://sqlite.org/")] },
                new CapturedTurn { Index = 4, Role = "user", Text = "And retries?" }
            ]
        });
        var r = _env.Get<ConversationPublisher>().Publish("chatgpt", "long-1");
        var text = File.ReadAllText(V(r.Transcript!.NotePath!));
        Assert.Contains("Paragraph 400: durable queues keep jobs safe across restarts.", text);
        Assert.DoesNotContain("truncated", text);
        Assert.Contains("File: design.pdf — referenced only, content not ingested", text);
        Assert.Contains("YouTube video: [Queues talk](https://www.youtube.com/watch?v=q1)", text);
        Assert.Contains("Image \\\"whiteboard\\\" (turn 0) is referenced only; its content was not ingested", text); // YAML-escaped in limitations
        Assert.Contains("Turn(s) 2–3 were not captured", text);
        Assert.Contains("linked pages were not fetched", text);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, "File: design.pdf — ").Count); // once in the list, once under its turn: attachment and media entries are merged
    }

    [Fact]
    public void F2_resettling_updates_the_transcript_in_place_and_a_user_edit_becomes_a_proposal()
    {
        var pub = _env.Get<ConversationPublisher>();
        Captures.Receive(Chat("t-1", "https://chatgpt.com/c/t-1", (0, "user", "first question"), (1, "assistant", "first answer")));
        var first = pub.Publish("chatgpt", "t-1").Transcript!;
        Assert.Equal("created", first.Outcome);
        Assert.Equal("unchanged", pub.Publish("chatgpt", "t-1").Transcript!.Outcome);

        Captures.Receive(Chat("t-1", "https://chatgpt.com/c/t-1", (2, "user", "second question"), (3, "assistant", "second answer")));
        var second = pub.Publish("chatgpt", "t-1").Transcript!;
        Assert.Equal("updated", second.Outcome);
        Assert.Equal(first.NotePath, second.NotePath);
        Assert.Contains("second answer", File.ReadAllText(V(second.NotePath!)));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(V(second.NotePath!))!, "*.md"));

        // You edit the transcript in Obsidian: Mindora never overwrites it, the next update is a proposal.
        File.AppendAllText(V(second.NotePath!), "\nMy annotation.\n");
        Captures.Receive(Chat("t-1", "https://chatgpt.com/c/t-1", (4, "user", "third question"), (5, "assistant", "third answer")));
        var third = pub.Publish("chatgpt", "t-1").Transcript!;
        Assert.Equal("proposed", third.Outcome);
        var onDisk = File.ReadAllText(V(second.NotePath!));
        Assert.Contains("My annotation.", onDisk);
        Assert.DoesNotContain("third answer", onDisk);
        Assert.Contains(_env.Get<VaultWriter>().ListProposals(), p => p.TargetPath == second.NotePath && p.ProposedContent.Contains("third answer"));
    }

    [Fact]
    public void F2_legacy_interface_text_is_left_out_of_the_transcript_but_kept_in_the_raw_capture()
    {
        // A turn stored by the old extension, before capture-time normalization existed.
        const string legacy = "Read memory\n\nYou haven’t told me your name yet. What should I call you?\n\n12 hours ago12 hours ago";
        Captures.Receive(new CapturePayload
        {
            Provider = "claude", ConversationId = "legacy-1", Url = "https://claude.ai/chat/legacy-1", Title = "Name question",
            Turns = [new CapturedTurn { Index = 0, Role = "user", Text = "what is my name?" }, new CapturedTurn { Index = 1, Role = "assistant", Text = "placeholder answer text" }]
        });
        using (var c = _env.Get<Store>().Db.Open())
            Db.Exec(c, "UPDATE captures SET text=$t WHERE conversation_id='legacy-1' AND role='assistant'", ("$t", legacy));

        var r = _env.Get<ConversationPublisher>().Publish("claude", "legacy-1").Transcript!;
        var note = File.ReadAllText(V(r.NotePath!));
        Assert.Contains("You haven’t told me your name yet. What should I call you?", note);
        Assert.DoesNotContain("hours ago", note);
        Assert.DoesNotContain("Read memory", note);
        using var c2 = _env.Get<Store>().Db.Open();
        Assert.Equal(legacy, Db.Scalar<string>(c2, "SELECT text FROM captures WHERE conversation_id='legacy-1' AND role='assistant'"));
    }

    [Fact]
    public void F2_transcripts_do_not_turn_classified_notes_into_duplicates()
    {
        Captures.Receive(Payloads.Conversation("conv-1"));
        var r = _env.Get<ConversationPublisher>().Publish("chatgpt", "conv-1");
        Assert.Equal("created", r.Outcome); // not "linked" to its own transcript
        Assert.Equal("created", r.Transcript!.Outcome);
    }

    // ---------------------------------------------------------------- keyed turns (signed-in ChatGPT, virtualized page)

    private static CapturePayload Keyed(string id, IEnumerable<string> order, params (string Key, string Role, string Text)[] turns) => new()
    {
        Provider = "chatgpt", ConversationId = id, Url = $"https://chatgpt.com/c/{id}", Title = "Signed-in " + id, Browser = "test",
        Order = order.ToList(),
        // The index the page gave is its page position, which changes as the page scrolls: always 0 here, to show it is ignored.
        Turns = turns.Select(t => new CapturedTurn { Index = 0, Role = t.Role, Text = t.Text, Key = t.Key }).ToList()
    };

    private List<string> Texts(string id) => Captures.CurrentTurns("chatgpt", id).Select(t => t.Text).ToList();

    [Fact]
    public void Keyed_turns_are_placed_by_key_and_visible_order_not_by_page_position()
    {
        string[] bottom = ["k3:user", "k3:assistant", "k4:user", "k4:assistant"];
        var r1 = Captures.Receive(Keyed("s1", bottom, ("k3:user", "user", "Q3"), ("k3:assistant", "assistant", "A3"), ("k4:user", "user", "Q4"), ("k4:assistant", "assistant", "A4")));
        Assert.Equal(4, r1.Stored);
        // Scrolled up: an earlier exchange comes into view, the last one leaves the page.
        string[] top = ["k2:user", "k2:assistant", "k3:user", "k3:assistant"];
        var r2 = Captures.Receive(Keyed("s1", top, ("k2:user", "user", "Q2"), ("k2:assistant", "assistant", "A2"), ("k3:user", "user", "Q3"), ("k3:assistant", "assistant", "A3")));
        Assert.Equal((2, 2, 0), (r2.Stored, r2.Duplicates, r2.Revised));
        Assert.Equal(["Q2", "A2", "Q3", "A3", "Q4", "A4"], Texts("s1"));
        // Scrolling back down sends nothing new and changes nothing.
        var r3 = Captures.Receive(Keyed("s1", bottom, ("k3:user", "user", "Q3"), ("k4:assistant", "assistant", "A4")));
        Assert.Equal((0, 2, 0), (r3.Stored, r3.Duplicates, r3.Revised));
        Assert.Equal(["Q2", "A2", "Q3", "A3", "Q4", "A4"], Texts("s1"));
        Assert.All(Captures.CurrentTurns("chatgpt", "s1"), t => Assert.Equal(1, t.Version));
    }

    [Fact]
    public void A_new_exchange_at_the_end_follows_the_last_known_one()
    {
        Captures.Receive(Keyed("s2", ["k1:user", "k1:assistant"], ("k1:user", "user", "Q1"), ("k1:assistant", "assistant", "A1")));
        Captures.Receive(Keyed("s2", ["k1:user", "k1:assistant", "k2:user", "k2:assistant"], ("k2:user", "user", "Q2"), ("k2:assistant", "assistant", "A2")));
        Assert.Equal(["Q1", "A1", "Q2", "A2"], Texts("s2"));
    }

    [Fact]
    public void A_regenerated_answer_under_the_same_key_is_a_new_version_in_place()
    {
        string[] order = ["k1:user", "k1:assistant", "k2:user", "k2:assistant"];
        Captures.Receive(Keyed("s3", order, ("k1:user", "user", "Q1"), ("k1:assistant", "assistant", "A1"), ("k2:user", "user", "Q2"), ("k2:assistant", "assistant", "A2")));
        var r = Captures.Receive(Keyed("s3", order, ("k1:assistant", "assistant", "A1 regenerated")));
        Assert.Equal((1, 1), (r.Stored, r.Revised));
        Assert.Equal(["Q1", "A1 regenerated", "Q2", "A2"], Texts("s3"));
        Assert.Equal(2, Captures.CurrentTurns("chatgpt", "s3")[1].Version);
    }

    [Fact]
    public void A_message_whose_neighbours_are_all_unknown_is_not_stored_rather_than_guessed()
    {
        Captures.Receive(Keyed("s4", ["k1:user", "k1:assistant"], ("k1:user", "user", "Q1"), ("k1:assistant", "assistant", "A1")));
        // A window far up the conversation, sharing no message with what is stored: its position cannot be read.
        var r = Captures.Receive(Keyed("s4", ["k8:user", "k8:assistant"], ("k8:user", "user", "Q8"), ("k8:assistant", "assistant", "A8")));
        Assert.Equal((0, 2), (r.Stored, r.Unplaced));
        Assert.Equal(["Q1", "A1"], Texts("s4"));
        using var c = _env.Get<Store>().Db.Open();
        Assert.Equal(1, Db.Scalar<int>(c, "SELECT COUNT(*) FROM audit WHERE event='capture.unplaced' AND subject='chatgpt:s4'"));
    }

    [Fact]
    public void Turns_stored_before_keys_existed_take_their_key_instead_of_being_duplicated()
    {
        Captures.Receive(Chat("s5", "https://chatgpt.com/c/s5", (0, "user", "Q1"), (1, "assistant", "A1")));
        var r = Captures.Receive(Keyed("s5", ["k1:user", "k1:assistant", "k2:user", "k2:assistant"],
            ("k1:user", "user", "Q1"), ("k1:assistant", "assistant", "A1"), ("k2:user", "user", "Q2"), ("k2:assistant", "assistant", "A2")));
        Assert.Equal((2, 2), (r.Stored, r.Duplicates));
        Assert.Equal(["Q1", "A1", "Q2", "A2"], Texts("s5"));
    }

    [Fact]
    public void An_unkeyed_message_seen_at_another_position_is_moved_not_a_new_version()
    {
        // Older extension: page-order numbering, so after scrolling exchange 2 arrived numbered as exchange 1.
        Captures.Receive(Chat("s6", "https://chatgpt.com/c/s6", (0, "user", "Q1"), (1, "assistant", "A1"), (2, "user", "Q2"), (3, "assistant", "A2")));
        var r = Captures.Receive(Chat("s6", "https://chatgpt.com/c/s6", (0, "user", "Q2"), (1, "assistant", "A2")));
        Assert.Equal((0, 0, 2), (r.Stored, r.Revised, r.Moved));
        Assert.Equal(["Q1", "A1", "Q2", "A2"], Texts("s6"));
        Assert.All(Captures.CurrentTurns("chatgpt", "s6"), t => Assert.Equal(1, t.Version));
    }

    [Theory]
    [InlineData("bad key", null)]
    [InlineData("k1:user", "bad key")]
    public void Turn_keys_and_order_are_validated(string key, string? orderEntry)
    {
        var p = Keyed("s7", orderEntry is null ? ["k1:user"] : [orderEntry], (key, "user", "Q"));
        Assert.NotNull(CaptureValidation.Validate(p));
    }

    // ---------------------------------------------------------------- rebuild of page-order-numbered conversations

    /// <summary>Stores one payload as the older extension did (page-order numbers; a different text at a number superseded the old one).</summary>
    private void OldPayload(string id, string at, params (int Index, string Role, string Text)[] turns)
    {
        using var c = _env.Get<Store>().Db.Open();
        Db.Exec(c, "INSERT OR IGNORE INTO conversations(provider,conversation_id,url,title,first_seen_at,last_activity_at,status) VALUES('chatgpt',$c,$u,'Old',$a,$a,'open')",
            ("$c", id), ("$u", $"https://chatgpt.com/c/{id}"), ("$a", at));
        foreach (var t in turns)
        {
            var prev = Db.Scalar<long?>(c, "SELECT id FROM captures WHERE conversation_id=$c AND turn_index=$i AND role=$r AND superseded_by IS NULL", ("$c", id), ("$i", t.Index), ("$r", t.Role));
            var n = Db.Scalar<long>(c, """
                INSERT INTO captures(provider,conversation_id,turn_index,role,turn_key,content_hash,text,url,complete,captured_at,received_at)
                VALUES('chatgpt',$c,$i,$r,$k,$h,$t,$u,1,$a,$a) RETURNING id
                """, ("$c", id), ("$i", t.Index), ("$r", t.Role), ("$k", $"{id}|{t.Index}|{t.Role}|{Guid.NewGuid():N}"),
                ("$h", Mindora.Core.Text.Fingerprints.ContentFingerprint(t.Text)), ("$t", t.Text), ("$u", $"https://chatgpt.com/c/{id}"), ("$a", at));
            if (prev is not null) Db.Exec(c, "UPDATE captures SET superseded_by=$n WHERE id=$o", ("$n", n), ("$o", prev));
        }
    }

    [Fact]
    public void Rebuild_recovers_messages_hidden_as_versions_and_their_order()
    {
        // Real conversation: Q1 A1 Q2 A2 Q3 A3. First the bottom of the page was captured, then the top (numbers shifted).
        OldPayload("old-1", "2026-12-06T10:00:00.000Z", (0, "user", "Q2"), (1, "assistant", "A2"), (2, "user", "Q3"), (3, "assistant", "A3"));
        OldPayload("old-1", "2026-12-06T10:01:00.000Z", (0, "user", "Q1"), (1, "assistant", "A1"), (2, "user", "Q2"), (3, "assistant", "A2"));
        Assert.Equal(["Q1", "A1", "Q2", "A2"], Texts("old-1")); // Q3 and A3 are lost behind other messages

        var rebuild = _env.Get<ConversationRebuild>();
        var plan = Assert.Single(rebuild.Plan(), p => p.ConversationId == "old-1");
        Assert.Equal("rebuild", plan.Verdict);
        Assert.Equal((8, 4, 6), (plan.Captures, plan.CurrentTurns, plan.DistinctMessages));
        Assert.Equal(["Q1", "A1", "Q2", "A2", "Q3", "A3"], plan.Turns.Select(t => t.Preview));
        Assert.Equal(["Q1", "A1", "Q2", "A2"], Texts("old-1")); // the plan changes nothing

        var manifest = Path.Combine(_env.Root, "rebuild-manifest.json");
        var done = rebuild.Apply([plan], manifest);
        Assert.Single(done);
        Assert.True(File.Exists(manifest));
        Assert.Equal(["Q1", "A1", "Q2", "A2", "Q3", "A3"], Texts("old-1"));
        Assert.All(Captures.CurrentTurns("chatgpt", "old-1"), t => Assert.Equal(1, t.Version));
        using var c = _env.Get<Store>().Db.Open();
        Assert.Equal(8, Db.Scalar<int>(c, "SELECT COUNT(*) FROM captures WHERE conversation_id='old-1'")); // nothing deleted
    }

    [Fact]
    public void Rebuild_leaves_for_review_what_it_cannot_order_and_skips_reliable_conversations()
    {
        // Two windows with no message in common: their relative order cannot be read.
        OldPayload("old-2", "2026-12-06T10:00:00.000Z", (0, "user", "Q3"), (1, "assistant", "A3"));
        OldPayload("old-2", "2026-12-06T10:01:00.000Z", (0, "user", "Q1"), (1, "assistant", "A1"));
        OldPayload("old-2", "2026-12-06T10:02:00.000Z", (2, "user", "Q1"));
        Captures.Receive(Chat("fine", "https://chatgpt.com/c/fine", (0, "user", "Q"), (1, "assistant", "A")));

        var plans = _env.Get<ConversationRebuild>().Plan();
        var old2 = Assert.Single(plans, p => p.ConversationId == "old-2");
        Assert.Equal("needs-review", old2.Verdict);
        Assert.Equal(2, old2.Segments);
        Assert.Equal("unchanged", Assert.Single(plans, p => p.ConversationId == "fine").Verdict);

        var before = Texts("old-2");
        Assert.Empty(_env.Get<ConversationRebuild>().Apply(plans, Path.Combine(_env.Root, "m.json")));
        Assert.Equal(before, Texts("old-2"));
        Assert.Contains("needs-review", RebuildReport.Render(plans, "test.db", false));
    }
}
