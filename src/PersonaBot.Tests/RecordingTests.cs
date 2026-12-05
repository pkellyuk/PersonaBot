using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>
/// Screenshots and recordings on the timeline (RECORDINGS.md): saved with who made them and why, frames
/// with their times, a time limit, and the bots' cu_snapshot and cu_record tools.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class RecordingTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    [Fact]
    public void ViewerSupportsShortenedPausesOriginalTimingAndFixedFrameDelays()
    {
        (int Index, TimeSpan Offset)[] frames =
        [
            (1, TimeSpan.FromMilliseconds(39)),
            (2, TimeSpan.FromMilliseconds(6906)),
            (3, TimeSpan.FromMilliseconds(32248)),
            (4, TimeSpan.FromMilliseconds(32748))
        ];

        Assert.Equal(new[] { 0, 2000, 4000, 4500 }.Select(ms => TimeSpan.FromMilliseconds(ms)),
            PersonaBotView.RecordingPlaybackOffsets(frames));
        Assert.Equal(new[] { 0, 6867, 32209, 32709 }.Select(ms => TimeSpan.FromMilliseconds(ms)),
            PersonaBotView.RecordingPlaybackOffsets(frames, skipLongPauses: false));
        Assert.Equal(new[] { 0, 250, 500, 750 }.Select(ms => TimeSpan.FromMilliseconds(ms)),
            PersonaBotView.RecordingPlaybackOffsets(frames, TimeSpan.FromMilliseconds(250)));
        Assert.Equal(TimeSpan.FromMilliseconds(32748), frames[^1].Offset);
    }

    [Fact]
    public void AScreenshotIsSavedWithWhoAndWhy()
    {
        var store = new RecordingStore();
        var persona = "test-" + Guid.NewGuid().ToString("N");
        var shot = store.AddScreenshot(Jpeg, "  The total is wrong  ", "Accountant", persona, "chat-1");
        try
        {
            Assert.Equal((RecordingKind.Screenshot, "The total is wrong", "Accountant", 1), (shot.Kind, shot.Reason, shot.MadeBy, shot.FrameCount));
            Assert.False(shot.IsLive);
            Assert.Equal(Jpeg, File.ReadAllBytes(shot.FramePath(1)));
            var listed = Assert.Single(store.List(persona));
            Assert.Equal((shot.Id, "chat-1"), (listed.Id, listed.ChatId));
            Assert.Equal([(1, TimeSpan.Zero)], listed.Frames());
            Assert.Throws<ArgumentException>(() => store.AddScreenshot(Jpeg, "   ", "Accountant", persona, null));
        }
        finally
        {
            store.Delete(shot.Id);
        }
        Assert.Empty(store.List(persona));
        Assert.False(Directory.Exists(shot.Folder));
    }

    [Fact]
    public void AVideoIsLiveUntilStoppedAndKeepsItsFrameTimes()
    {
        var store = new RecordingStore();
        var persona = "test-" + Guid.NewGuid().ToString("N");
        var video = store.StartVideo("Reproducing the checkout bug", "Website Tester", persona, null);
        var id = video.Recording.Id;
        try
        {
            Assert.True(store.Get(id)!.IsLive);
            Assert.True(video.AddFrame(Jpeg));
            Assert.True(video.AddFrame(Jpeg));
            Recording? announced = null;
            video.Stopped += r => announced = r;
            var done = video.Stop("The Pay button stays disabled after a valid card.");
            Assert.Same(done, announced);
            Assert.False(video.AddFrame(Jpeg));
            Assert.Same(done, video.Stop("again"));
            var saved = store.Get(id)!;
            Assert.False(saved.IsLive);
            Assert.Equal((2, "The Pay button stays disabled after a valid card."), (saved.FrameCount, saved.Summary));
            var frames = saved.Frames();
            Assert.Equal([1, 2], frames.Select(f => f.Index));
            Assert.True(frames[1].Offset >= frames[0].Offset);
        }
        finally
        {
            store.Delete(id);
        }
    }

    [Fact]
    public void TheTimelineIsOldestFirstForOneBot()
    {
        var store = new RecordingStore();
        var persona = "test-" + Guid.NewGuid().ToString("N");
        var first = store.AddScreenshot(Jpeg, "first", "You", persona, null);
        Thread.Sleep(20);
        var second = store.AddScreenshot(Jpeg, "second", "You", persona, null);
        var other = store.AddScreenshot(Jpeg, "someone else's", "You", persona + "-other", null);
        try
        {
            Assert.Equal(["first", "second"], store.List(persona).Select(r => r.Reason));
        }
        finally
        {
            foreach (var r in new[] { first, second, other }) store.Delete(r.Id);
        }
    }

    [Fact]
    public void AChatRecordingPageRemainsStableAfterItsCursorIsDeleted()
    {
        var store = new RecordingStore();
        var chat = Guid.NewGuid().ToString("N");
        var first = store.AddScreenshot(Jpeg, "first", "You", null, chat);
        var second = store.AddScreenshot(Jpeg, "second", "You", null, chat);
        var other = store.AddScreenshot(Jpeg, "another chat", "You", null, "other-" + chat);
        try
        {
            var newest = Assert.Single(store.List(null, limit: 1, chatId: chat));
            var older = newest.Id == first.Id ? second : first;
            store.Delete(newest.Id);
            var next = Assert.Single(store.List(null, limit: 1, chatId: chat, before: (newest.StartedAt, newest.Id)));
            Assert.Equal(older.Id, next.Id);
        }
        finally
        {
            foreach (var item in new[] { first, second, other })
                if (store.Get(item.Id) != null) store.Delete(item.Id);
        }
    }

    [Fact]
    public void CompanionRecordingEditsAreScopedToTheChatAndPreserveUntouchedFields()
    {
        var store = new RecordingStore();
        var chat = Guid.NewGuid().ToString("N");
        var shot = store.AddScreenshot(Jpeg, "Sample", "You", null, chat);
        try
        {
            var edit = new CompanionRecordingEdit(RecordingCategory.UiIssue, 8, true, RecordingIssueStatus.Open, "Keep this note");
            Assert.Throws<ArgumentException>(() => store.SaveDetailsForChat("other-" + chat, shot.Id, edit));
            store.SaveDetailsForChat(chat, shot.Id, edit);
            store.SaveDetailsForChat(chat, shot.Id, new(null, null, true, null, null));
            var saved = Assert.IsType<Recording>(store.Get(shot.Id));
            Assert.Null(saved.IssueStatus);
            Assert.Equal(new RecordingClassification(RecordingCategory.UiIssue, 8), saved.Classification);
            Assert.Equal("Keep this note", saved.IssueNotes);
            Assert.Throws<ArgumentException>(() => store.SaveDetailsForChat(chat, shot.Id, edit with { Priority = 11 }));
        }
        finally { store.Delete(shot.Id); }
    }

    [Fact]
    public void IssueStatusAndNotesPersistIndependentlyOfClassificationAndVideoCompletion()
    {
        var store = new RecordingStore();
        var chat = Guid.NewGuid().ToString("N");
        var shot = store.AddScreenshot(Jpeg, "Checkout alignment", "Tester", null, chat);
        var video = store.StartVideo("Reproduce the checkout issue", "Tester", null, chat);
        var live = video.Recording;
        var classification = new RecordingClassification(RecordingCategory.UiIssue, 5);
        const string notes = "Recheck 'Pay now' after the fix.\nAlso verify at phone width.";
        try
        {
            Assert.Null(store.Get(shot.Id)!.IssueStatus);
            Assert.Empty(store.Get(shot.Id)!.IssueNotes);

            // An AI review can classify a recording while the user is editing its notes.
            Assert.True(store.SetClassificationForChat(chat, shot.Id, classification));
            store.SaveDetails(shot, shot.Classification, RecordingIssueStatus.Open, notes);
            store.SaveDetails(live, classification, RecordingIssueStatus.InProgress, "Waiting for a second run.");
            video.Stop("The video summary is independent.");

            var reloadedStore = new RecordingStore();
            var saved = reloadedStore.Get(shot.Id)!;
            Assert.Equal((classification, RecordingIssueStatus.Open, notes), (saved.Classification, saved.IssueStatus, saved.IssueNotes));
            Assert.Equal((classification, RecordingIssueStatus.InProgress, "Waiting for a second run.", "The video summary is independent."),
                reloadedStore.List(null, chatId: chat).Where(item => item.Id == live.Id)
                    .Select(item => (item.Classification, item.IssueStatus, item.IssueNotes, item.Summary)).Single());
            Assert.Equal(shot.Id, Assert.Single(RecordingBrowse.Find(reloadedStore.List(null, chatId: chat), "phone width",
                null, null, null, RecordingIssueFilter.Any, RecordingSort.Newest, CancellationToken.None)).Recording.Id);

            // The library's issue-status filter: each status, and recordings without one.
            var visible = reloadedStore.List(null, chatId: chat);
            string[] Ids(RecordingIssueFilter filter) => RecordingBrowse.Find(visible, "", null, null, null, filter,
                RecordingSort.Newest, CancellationToken.None).Select(row => row.Recording.Id).ToArray();
            Assert.Equal(new[] { shot.Id }, Ids(RecordingIssueFilter.Open));
            Assert.Equal(new[] { live.Id }, Ids(RecordingIssueFilter.InProgress));
            Assert.Empty(Ids(RecordingIssueFilter.Closed));
            Assert.Empty(Ids(RecordingIssueFilter.NoStatus));
            Assert.Equal(2, Ids(RecordingIssueFilter.Any).Length);
            // A search narrows within the filter: the notes match "phone width", but not while only in-progress issues show.
            Assert.Empty(RecordingBrowse.Find(visible, "phone width", null, null, null, RecordingIssueFilter.InProgress,
                RecordingSort.Newest, CancellationToken.None));

            reloadedStore.SaveDetails(saved, classification, RecordingIssueStatus.Closed, "");
            saved = reloadedStore.Get(shot.Id)!;
            Assert.Equal(RecordingIssueStatus.Closed, saved.IssueStatus);
            Assert.Empty(saved.IssueNotes);
            reloadedStore.SaveDetails(saved, classification, null, "");
            Assert.Null(reloadedStore.Get(shot.Id)!.IssueStatus);
        }
        finally
        {
            if (!video.IsStopped) video.Stop(null);
            store.Delete(shot.Id);
            store.Delete(live.Id);
        }
    }

    [Fact]
    public void TheIssueStatusFilterFollowsTheStatusesOrder()
    {
        // The library's picker lists "any", then each status in RecordingIssueStatus's order, then "no status".
        Assert.Equal(Enum.GetNames<RecordingIssueStatus>(), Enum.GetNames<RecordingIssueFilter>()[1..^1]);
        Assert.Equal(RecordingIssueFilter.Any, default(RecordingIssueFilter));
        foreach (var status in Enum.GetValues<RecordingIssueStatus>())
        {
            var filter = (RecordingIssueFilter)((int)status + 1);
            Assert.True(RecordingBrowse.Keeps(filter, status));
            Assert.False(RecordingBrowse.Keeps(filter, null));
            Assert.True(RecordingBrowse.Keeps(RecordingIssueFilter.Any, status));
            Assert.False(RecordingBrowse.Keeps(RecordingIssueFilter.NoStatus, status));
        }
        Assert.True(RecordingBrowse.Keeps(RecordingIssueFilter.NoStatus, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingBrowse.Keeps((RecordingIssueFilter)99, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingBrowse.Find([], "", null, null, null, (RecordingIssueFilter)99,
            RecordingSort.Newest, CancellationToken.None));
    }

    [Fact]
    public void BrowsingFiltersAndSortsClassifiedRecordingsWithinOneChat()
    {
        var store = new RecordingStore();
        var chat = Guid.NewGuid().ToString("N");
        var low = store.AddScreenshot(Jpeg, "Checkout alignment", "Tester", "same-persona", chat,
            new RecordingClassification(RecordingCategory.UiIssue, 2));
        var high = store.AddScreenshot(Jpeg, "Checkout button missing", "Tester", "same-persona", chat);
        var other = store.AddScreenshot(Jpeg, "Checkout failure in another chat", "Tester", "same-persona", chat + "-other",
            new RecordingClassification(RecordingCategory.UiIssue, 10));
        try
        {
            Assert.Equal(default, store.Get(high.Id)!.Classification);
            store.SetClassification(high.Id, new RecordingClassification(RecordingCategory.UiIssue, 9));
            var visible = store.List(null, chatId: chat);
            var ordered = RecordingBrowse.Find(visible, "checkout", RecordingCategory.UiIssue, null,
                RecordingKind.Screenshot, RecordingIssueFilter.Any, RecordingSort.HighestPriority, CancellationToken.None);
            Assert.Equal(new[] { high.Id, low.Id }, ordered.Select(row => row.Recording.Id));
            Assert.Equal(high.Id, Assert.Single(RecordingBrowse.Find(visible, "UI Issue", null, 9, null,
                RecordingIssueFilter.Any, RecordingSort.Newest, CancellationToken.None)).Recording.Id);
            // Neither has an issue status yet, so only "no status" keeps them.
            Assert.Equal(2, RecordingBrowse.Find(visible, "", null, null, null, RecordingIssueFilter.NoStatus,
                RecordingSort.Newest, CancellationToken.None).Count);
            Assert.Empty(RecordingBrowse.Find(visible, "", null, null, null, RecordingIssueFilter.Open,
                RecordingSort.Newest, CancellationToken.None));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RecordingClassification(RecordingCategory.UiIssue, 11));
        }
        finally
        {
            foreach (var recording in new[] { low, high, other }) store.Delete(recording.Id);
        }
    }

    [Fact]
    public async Task TheAiCanClassifySavedEvidenceOnlyInTheCallingChat()
    {
        var store = new RecordingStore();
        var shot = store.AddScreenshot(Jpeg, "The dialog overlaps the button", "Tester", "test", "review-chat");
        var tool = new ClassifyRecordingTool(() => store);
        var args = JsonSerializer.Serialize(new { recordingId = shot.Id, category = "UI Issue", priority = 4 });
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await tool.ExecuteAsync(args, new ToolContext { SessionId = "other-chat" }));
            Assert.Equal(default, store.Get(shot.Id)!.Classification);
            await tool.ExecuteAsync(args, new ToolContext { SessionId = "review-chat" });
            Assert.Equal(new RecordingClassification(RecordingCategory.UiIssue, 4), store.Get(shot.Id)!.Classification);
        }
        finally { store.Delete(shot.Id); }
    }

    [Fact]
    public async Task TheReviewOnlySendsUnclassifiedScreenshotsAndKeepsAnEditMadeDuringReview()
    {
        var store = new RecordingStore();
        var chat = Guid.NewGuid().ToString("N");
        var shot = store.AddScreenshot(Jpeg, "Checkout error", "Tester", null, chat);
        var concurrent = store.AddScreenshot(Jpeg, "Editing this", "Tester", null, chat);
        var other = store.AddScreenshot(Jpeg, "Other chat", "Tester", null, chat + "-other");
        var manual = new RecordingClassification(RecordingCategory.UiIssue, 3);
        var classified = store.AddScreenshot(Jpeg, "Already classified", "Tester", null, chat, manual);
        var video = store.StartVideo("Video", "Tester", null, chat).Stop(null);
        var requests = 0;
        var provider = new ReviewProvider(messages =>
        {
            requests++;
            var evidence = messages[^1];
            Assert.Equal(Jpeg, Convert.FromBase64String(Assert.Single(evidence.Attachments).Base64Data!));
            if (evidence.Content.Contains("Editing this")) store.SetClassification(concurrent.Id, manual);
            return "{\"category\":\"Observed Error\",\"priority\":8}";
        });
        try
        {
            var result = await RecordingReview.ReviewAsync(store, chat, () => provider, "fixture", new Progress<RecordingReviewProgress>(), CancellationToken.None);
            Assert.Equal(new RecordingReviewProgress(2, 2, 1, 1), result);
            Assert.Equal(2, requests);
            Assert.Equal(new RecordingClassification(RecordingCategory.ObservedError, 8), store.Get(shot.Id)!.Classification);
            Assert.Equal(manual, store.Get(concurrent.Id)!.Classification);
            Assert.Equal(manual, store.Get(classified.Id)!.Classification);
            Assert.Equal(default, store.Get(other.Id)!.Classification);
            Assert.Equal(default, store.Get(video.Id)!.Classification);
        }
        finally
        {
            foreach (var item in new[] { shot, concurrent, other, classified, video }) store.Delete(item.Id);
        }
    }

    private sealed class ReviewProvider(Func<List<Message>, string> reply) : IAIProvider
    {
        public string Id => "recording-review-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Assert.Empty(tools);
            return Task.FromResult(new AIResponse { Text = reply(messages) });
        }
    }

    [Fact]
    public async Task TheBotsToolsRecordWithTheirNameAndReason()
    {
        var recorder = new FakeRecorder();
        var snapshot = new SnapshotTool(() => recorder).For("Coder");
        var result = await snapshot.ExecuteAsync(JsonSerializer.Serialize(new { reason = "Build failed with 3 errors" }), new ToolContext());
        Assert.Contains("Build failed with 3 errors", result.Output);
        Assert.Equal(("snapshot", "Build failed with 3 errors", "Coder"), recorder.Calls[^1]);

        var record = new RecordTool(() => recorder).For("Coder");
        await record.ExecuteAsync("""{"action":"start","reason":"Reproduce the crash","category":"Observed Error","priority":10}""",
            new ToolContext { SessionId = "issue-chat" });
        Assert.Equal("issue-chat", recorder.Active!.ChatId);
        Assert.Equal(new RecordingClassification(RecordingCategory.ObservedError, 10), recorder.Active.Classification);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            snapshot.ExecuteAsync("""{"reason":"x","priority":11}""", new ToolContext()));
        Assert.Equal(("start", "Reproduce the crash", "Coder"), recorder.Calls[^1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => record.ExecuteAsync("""{"action":"start","reason":"again"}""", new ToolContext()));
        var stopped = await record.ExecuteAsync("""{"action":"stop","summary":"Crashes on save"}""", new ToolContext());
        Assert.Contains("Saved a", stopped.Output);
        Assert.Equal(("stop", "Crashes on save", "Coder"), recorder.Calls[^1]);
        var nothing = await record.ExecuteAsync("""{"action":"stop"}""", new ToolContext());
        Assert.Contains("No recording was running", nothing.Output);
        await Assert.ThrowsAsync<ArgumentException>(() => record.ExecuteAsync("""{"action":"pause"}""", new ToolContext()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SnapshotTool(() => null).ExecuteAsync("""{"reason":"x"}""", new ToolContext()));
    }

    [Fact]
    public async Task EveryBotHasTheToolsAndIsToldToKeepEvidence()
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new NoShell());
            using (tools.Session)
            {
                Assert.Contains("cu_snapshot", tools.Ids);
                Assert.Contains("cu_record", tools.Ids);
                // As a persona, the timeline names the bot.
                var recorder = new FakeRecorder();
                tools.Recorder = recorder;
                var tester = DefaultPersonas.All.First(p => p.LinuxUser == null);
                await tools.ExecuteAsync("cu_snapshot", """{"reason":"Broken image on the home page"}""", CancellationToken.None, GuestAccount.For(tester, GuestProfile.QemuTinyCore));
                Assert.Equal(tester.Name, recorder.Calls[^1].By);
            }
        }
        foreach (var persona in DefaultPersonas.All)
        {
            var prompt = GuestProfile.QemuTinyCore.BuildSystemPrompt(persona, DefaultPersonas.All);
            Assert.Contains("cu_snapshot", prompt);
            Assert.Contains("cu_record", prompt);
        }
        Assert.Equal("Taking a screenshot for the timeline", ActivityText.ForTool("cu_snapshot", "{}"));
        Assert.Equal("Saving the screen recording", ActivityText.ForTool("cu_record", """{"action":"stop"}"""));
    }

    private sealed class FakeRecorder : IScreenRecorder
    {
        public List<(string Action, string? Text, string By)> Calls { get; } = [];

        public Recording? Active { get; private set; }

        private static Recording Make(RecordingKind kind, string reason, string by) =>
            new("id", kind, null, null, by, reason, null, DateTimeOffset.UtcNow, kind == RecordingKind.Screenshot ? DateTimeOffset.UtcNow : null, ".", 1);

        public Task<Recording> SnapshotAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null)
        {
            Calls.Add(("snapshot", reason, madeBy));
            return Task.FromResult(Make(RecordingKind.Screenshot, reason, madeBy) with { Classification = classification, ChatId = chatId });
        }

        public Task<Recording> StartAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null)
        {
            Calls.Add(("start", reason, madeBy));
            Active = Make(RecordingKind.Video, reason, madeBy) with { Classification = classification, ChatId = chatId };
            return Task.FromResult(Active);
        }

        public Task<Recording?> StopAsync(string? summary, CancellationToken token, string? chatId = null)
        {
            if (Active == null) return Task.FromResult<Recording?>(null);
            Calls.Add(("stop", summary, Active.MadeBy));
            var done = Active with { Summary = summary, EndedAt = DateTimeOffset.UtcNow };
            Active = null;
            return Task.FromResult<Recording?>(done);
        }
    }

    private sealed class NoShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
