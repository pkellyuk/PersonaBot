using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using PersonaBot;
using Xunit;

/// <summary>
/// The chat store over Automaton's database. Each test uses its own Automaton project, so tests share
/// the temporary database (see TestDataFolder) without seeing each other's chats.
/// </summary>
public sealed class ChatStoreTests
{
    private static string NewProject() => "test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void CompanionCreationIsRetryableWithoutSwitchingTheDesktopChat()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var current = store.ActiveId;
        var requestId = Guid.NewGuid();
        var created = ChatStore.CreateFromCompanion(project, "Test Persona", requestId);
        var retried = ChatStore.CreateFromCompanion(project, "Test Persona", requestId);

        Assert.Equal(created.Id, retried.Id);
        Assert.Equal(current, store.ActiveId);
        Assert.Equal([current, created.Id], store.Chats.Select(chat => chat.Id));
        Assert.Empty(store.Load(created.Id).Transcript);
        Assert.Throws<InvalidOperationException>(() => ChatStore.CreateFromCompanion(NewProject(), "Other Persona", requestId));
    }

    [Fact]
    public void FirstCompanionChatBecomesUsableWhenTheDesktopOpensThatPersona()
    {
        var project = NewProject();
        var created = ChatStore.CreateFromCompanion(project, "New Persona", Guid.NewGuid());
        var store = new ChatStore(project);
        Assert.Equal(created.Id, store.ActiveId);
        Assert.Equal(created.Id, Assert.Single(store.Chats).Id);
        Assert.Empty(store.Load(created.Id).Transcript);
        store.Save(created.Id, new SessionState { Transcript = [new("You", "First message from Android", null, DateTimeOffset.UtcNow)] });
        Assert.Equal("First message from Android", Assert.Single(store.Load(created.Id).Transcript).Text);
    }

    [Fact]
    public void CompanionQueueCancellationAndImageLookupPreserveTheRestOfTheSavedChat()
    {
        var store = new ChatStore(NewProject());
        var chat = store.ActiveId;
        var time = DateTimeOffset.UtcNow;
        byte[] image = [1, 2, 3];
        store.Save(chat, new SessionState
        {
            Transcript = [new("You", "Look at this", image, time)],
            Queue = [new("one", "First", image, time), new("two", "Second", null, time)]
        });
        var queued = ChatStore.ReadCompanionQueue(chat);
        Assert.Equal(["one", "two"], queued.Select(item => item.Id));
        Assert.True(queued[0].HasAttachments);
        Assert.False(ChatStore.CancelCompanionQueueItem(store.Create().Id, "one"));
        Assert.True(ChatStore.CancelCompanionQueueItem(chat, "one"));
        Assert.False(ChatStore.CancelCompanionQueueItem(chat, "one"));
        Assert.Equal("two", Assert.Single(store.Load(chat).Queue).Id);
        Assert.Equal(0, Assert.Single(ChatStore.ReadCompanionHistory(chat, null).Messages!).ImagePosition);
        Assert.Null(ChatStore.ReadCompanionImage(chat, 0, time.AddSeconds(1)));
        Assert.Equal(image, ChatStore.ReadCompanionImage(chat, 0, time));
    }

    [Fact]
    public async Task CompanionHumanSpeechCanLookUpTheFullBotReplyFromAHistoryTimestamp()
    {
        var store = new ChatStore(NewProject());
        var chat = store.ActiveId;
        var time = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(1));
        var text = new string('x', 12_500) + " Exact permissions: `drwxrwxrwx`.";
        store.Save(chat, new SessionState
        {
            Transcript = [new("You", "Check this", null, time.AddSeconds(-1)), new("PersonaBot", text, null, time)]
        });
        var history = ChatStore.ReadCompanionHistory(chat, null) with { HumanSpeech = true };
        using var wire = new MemoryStream();
        await AndroidCompanionProtocol.WriteAsync(wire, history, AndroidCompanionProtocol.MaxReplyBytes, CancellationToken.None);
        wire.Position = 0;
        var received = await AndroidCompanionProtocol.ReadAsync<CompanionReply>(wire, AndroidCompanionProtocol.MaxReplyBytes, CancellationToken.None);
        Assert.True(received.HumanSpeech);
        Assert.Null(received.SpokenReply);
        Assert.Equal(text, ChatStore.ReadCompanionBotReply(chat, received.Messages![1].Time));
        Assert.Null(ChatStore.ReadCompanionBotReply(chat, received.Messages[0].Time));
    }

    [Fact]
    public void ChatsKeepCreationOrderOnSelectionAndPersistManualOrder()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var first = store.ActiveId;
        var second = store.Create().Id;
        var third = store.Create().Id;
        store.Activate(first);
        store.Save(first, new SessionState { Draft = "Changed after the other chats were created" });
        Assert.Equal(new[] { first, second, third }, store.Chats.Select(chat => chat.Id));

        Assert.True(store.Move(third, first, after: false));
        Assert.True(store.Move(first, second, after: true));
        Assert.False(store.Move(first, second, after: true));
        var fourth = store.Create().Id;
        store = new ChatStore(project);
        Assert.Equal(new[] { third, second, first, fourth }, store.Chats.Select(chat => chat.Id));
    }

    [Fact]
    public void PinningKeepsTheSavedOrderAndMovesStayInsideTheirProjectAndPinGroup()
    {
        var store = new ChatStore(NewProject());
        var a = store.ActiveId;
        var b = store.Create().Id;
        var c = store.Create().Id;
        var foreign = new ChatStore(NewProject()).ActiveId;
        store.Pin(b, true);
        store.Pin(c, true);
        Assert.False(store.Move(a, b, after: false));
        Assert.False(store.Move(b, foreign, after: false));
        Assert.True(store.Move(c, b, after: false));
        Assert.Equal(new[] { c, b, a }, store.Chats.Select(chat => chat.Id));
        store.Pin(c, false);
        store.Pin(b, false);
        Assert.Equal(new[] { a, c, b }, store.Chats.Select(chat => chat.Id));
    }

    [Fact]
    public void MigratesLegacyOnceAndKeepsConversationsSeparateFromCheckpoint()
    {
        var project = NewProject();
        var legacy = new SessionState { SnapshotTag = "personabot-test", Draft = "original draft", Transcript = [new("You", "Test checkout", null, DateTimeOffset.Now)] };
        var store = new ChatStore(project, legacy);
        var first = store.ActiveId;
        Assert.Null(store.Load(first).SnapshotTag);
        Assert.Equal("Test checkout", store.Chats.Single().Title);
        var second = store.Create().Id;
        store.Save(second, new SessionState { Draft = "second draft" });
        store = new ChatStore(project, legacy);
        Assert.Equal(second, store.ActiveId);
        Assert.Equal(2, store.Chats.Count);
        Assert.Equal("original draft", store.Load(first).Draft);
        Assert.Equal("second draft", store.Load(second).Draft);
    }

    [Fact]
    public void RenameAndPinPersistAndExplicitNameSurvivesSaving()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var first = store.ActiveId; store.Create();
        store.Rename(first, "Checkout regression"); store.Pin(first, true);
        store.Save(first, new SessionState { Transcript = [new("You", "Different prompt", null, DateTimeOffset.Now)] });
        store = new ChatStore(project);
        Assert.Equal(first, store.Chats[0].Id);
        Assert.True(store.Chats[0].Pinned);
        Assert.Equal("Checkout regression", store.Chats[0].Title);
    }

    [Fact]
    public void DeletingLastChatCreatesEmptyChatAndDoesNotRemigrateLegacy()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var deleted = store.ActiveId;
        store.Delete(deleted);
        store = new ChatStore(project, new SessionState { Draft = "must not return" });
        Assert.Single(store.Chats);
        Assert.NotEqual(deleted, store.ActiveId);
        Assert.Equal("", store.Load(store.ActiveId).Draft);
        Assert.Null(new ConversationPersistenceService(store.StateId(deleted), project).LoadStateAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public void EverythingInAChatRoundTrips()
    {
        var store = new ChatStore(NewProject());
        var id = store.ActiveId;
        var time = DateTimeOffset.Parse("2026-11-13T18:00:00+00:00");
        var saved = new SessionState
        {
            Draft = "half-typed", Attachment = [9, 8, 7], AiPaused = true, Interrupted = true,
            History = [new Message { Role = "system", Content = "You are PersonaBot" }, new Message { Role = "user", Content = "Test the basket" }, new Message { Role = "assistant", Content = "On it" }],
            PendingInstructions = [TestingChat.CreateInstruction("Mind the cookie banner", [1, 2])],
            Transcript = [new("You", "Test the basket", null, time), new("Tool", "cu_screenshot", [4, 5, 6], time.AddSeconds(1)), new("PersonaBot", "On it", null, time.AddSeconds(2))],
            Queue = [new QueuedMessage("q1", "then the checkout", null, time), new QueuedMessage("q2", "and the footer", [3], time)]
        };
        store.Save(id, saved);

        var loaded = store.Load(id);
        Assert.Equal("half-typed", loaded.Draft);
        Assert.Equal(new byte[] { 9, 8, 7 }, loaded.Attachment);
        Assert.True(loaded.AiPaused);
        Assert.True(loaded.Interrupted);
        Assert.Equal(["system", "user", "assistant"], loaded.History.Select(m => m.Role));
        Assert.Equal("Test the basket", loaded.History[1].Content);
        Assert.Contains("Mind the cookie banner", loaded.PendingInstructions.Single().Content);
        Assert.Single(loaded.PendingInstructions[0].Attachments);
        Assert.Equal(["You", "Tool", "PersonaBot"], loaded.Transcript.Select(e => e.Role));
        Assert.Equal(new byte[] { 4, 5, 6 }, loaded.Transcript[1].Image);
        Assert.Equal(time.AddSeconds(2), loaded.Transcript[2].Time);
        Assert.Equal(["then the checkout", "and the footer"], loaded.Queue.Select(q => q.Text));
        Assert.Equal(new byte[] { 3 }, loaded.Queue[1].Image);
        Assert.Equal("Test the basket", store.Chats.Single().Title);
    }

    [Fact]
    public void ClearingAChatEmptiesItButKeepsTheChatAndWhatIsTyped()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var id = store.ActiveId;
        var other = store.Create().Id;
        store.Activate(id);
        var time = DateTimeOffset.Parse("2026-11-15T13:00:00+00:00");
        store.Save(id, new SessionState
        {
            Draft = "next question", Attachment = [1, 2], AiPaused = true, Interrupted = true,
            History = [new Message { Role = "user", Content = "Test the basket" }, new Message { Role = "assistant", Content = "On it" }],
            PendingInstructions = [TestingChat.CreateInstruction("Mind the cookie banner")],
            Transcript = [new("You", "Test the basket", null, time), new("PersonaBot", "On it", null, time.AddSeconds(1))],
            Queue = [new QueuedMessage("q1", "then the checkout", null, time)]
        });
        store.Save(other, new SessionState { Transcript = [new("You", "Leave me alone", null, time)] });
        Assert.Equal("Test the basket", store.Chats.Single(c => c.Id == id).Title);

        store.Clear(id);
        store = new ChatStore(project);
        var cleared = store.Load(id);
        Assert.Empty(cleared.Transcript);
        Assert.Empty(cleared.History);
        Assert.Empty(cleared.PendingInstructions);
        Assert.Empty(cleared.Queue);
        Assert.False(cleared.AiPaused);
        Assert.False(cleared.Interrupted);
        // What is typed in the box, and its attachment, stay; the chat stays open, with its automatic name gone.
        Assert.Equal("next question", cleared.Draft);
        Assert.Equal(new byte[] { 1, 2 }, cleared.Attachment);
        Assert.Equal(id, store.ActiveId);
        Assert.Equal(2, store.Chats.Count);
        Assert.Equal(new SavedChat().Title, store.Chats.Single(c => c.Id == id).Title);
        // Other chats are untouched.
        Assert.Equal("Leave me alone", store.Load(other).Transcript.Single().Text);
        // The next message names it again.
        store.Save(id, new SessionState { Transcript = [new("You", "Try the search box", null, time)] });
        Assert.Equal("Try the search box", store.Chats.Single(c => c.Id == id).Title);
    }

    [Fact]
    public void ClearingKeepsANameThePersonGaveAndThePin()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var id = store.ActiveId;
        store.Rename(id, "Checkout regression"); store.Pin(id, true);
        store.Save(id, new SessionState { Transcript = [new("You", "Something", null, DateTimeOffset.Now)] });
        store.Clear(id);
        store = new ChatStore(project);
        var chat = store.Chats.Single(c => c.Id == id);
        Assert.Equal("Checkout regression", chat.Title);
        Assert.True(chat.Pinned);
        Assert.Empty(store.Load(id).Transcript);
        Assert.Throws<ArgumentException>(() => store.Clear(Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void TranscriptOnlyAppendsNewEntries()
    {
        var store = new ChatStore(NewProject());
        var id = store.ActiveId;
        var time = DateTimeOffset.Now;
        var transcript = new List<TranscriptEntry> { new("You", "one", [1], time) };
        store.Save(id, new SessionState { Transcript = transcript.ToList() });
        transcript.Add(new("PersonaBot", "two", null, time.AddSeconds(1)));
        store.Save(id, new SessionState { Transcript = transcript.ToList() });
        Assert.Equal(["one", "two"], store.Load(id).Transcript.Select(e => e.Text));

        // A transcript that no longer starts the same way is rewritten, not appended to.
        store.Save(id, new SessionState { Transcript = [new("You", "different", null, time)] });
        Assert.Equal(["different"], store.Load(id).Transcript.Select(e => e.Text));
    }

    [Fact]
    public void ChatsAreAutomatonThreadsAndConversations()
    {
        var project = NewProject();
        var store = new ChatStore(project);
        var id = store.ActiveId;
        store.Save(id, new SessionState { History = [new Message { Role = "user", Content = "Hello Automaton" }], Transcript = [new("You", "Hello Automaton", null, DateTimeOffset.Now)] });

        var db = ConfigDatabase.Instance;
        var thread = db.GetThread(id)!;
        Assert.Equal(project, thread["ProjectId"]);
        Assert.Equal("Hello Automaton", thread["Name"]);
        Assert.Equal(store.StateId(id), thread["StateFilePath"]);
        var conversation = new ConversationPersistenceService(store.StateId(id), project).LoadStateAsync().GetAwaiter().GetResult()!;
        Assert.Equal(ChatStore.Agent, conversation.Agent);
        Assert.Equal("Hello Automaton", conversation.Messages.Single().Content);
    }

    [Fact]
    public void TheDatabaseIsPersonaBotsOwnNotTheUsersAutomaton()
    {
        var db = PersonaBotDatabase.EnsureReady();
        Assert.Equal(Path.GetFullPath(Path.Combine(TestDataFolder.Root, "config.db")), Path.GetFullPath(db.DatabasePath), ignoreCase: true);
        var userAutomaton = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".automaton");
        Assert.DoesNotContain(userAutomaton, db.DatabasePath, StringComparison.OrdinalIgnoreCase);
    }
}
