using System.Text.Json;
using Automaton.Core.Interfaces;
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
    public async Task TheBotsToolsRecordWithTheirNameAndReason()
    {
        var recorder = new FakeRecorder();
        var snapshot = new SnapshotTool(() => recorder).For("Coder");
        var result = await snapshot.ExecuteAsync(JsonSerializer.Serialize(new { reason = "Build failed with 3 errors" }), new ToolContext());
        Assert.Contains("Build failed with 3 errors", result.Output);
        Assert.Equal(("snapshot", "Build failed with 3 errors", "Coder"), recorder.Calls[^1]);

        var record = new RecordTool(() => recorder).For("Coder");
        await record.ExecuteAsync("""{"action":"start","reason":"Reproduce the crash"}""", new ToolContext());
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

        public Task<Recording> SnapshotAsync(string reason, string madeBy, CancellationToken token)
        {
            Calls.Add(("snapshot", reason, madeBy));
            return Task.FromResult(Make(RecordingKind.Screenshot, reason, madeBy));
        }

        public Task<Recording> StartAsync(string reason, string madeBy, CancellationToken token)
        {
            Calls.Add(("start", reason, madeBy));
            Active = Make(RecordingKind.Video, reason, madeBy);
            return Task.FromResult(Active);
        }

        public Task<Recording?> StopAsync(string? summary, CancellationToken token)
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
