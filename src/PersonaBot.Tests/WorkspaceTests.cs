using Avalonia;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using System.Text.Json;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

public sealed class WorkspaceTests
{
    [Fact]
    public async Task ManualChangesAreReportedOnceWithoutPausingTheConversation()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var provider = new CallbackProvider((messages, _) =>
        {
            Assert.Single(messages.Where(m => m.Content.Contains("operator interacted with the guest desktop manually")));
            return Task.FromResult(new AIResponse { Text = "Continuing" });
        });
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider);
        chat.NotifyOperatorInteraction(); chat.NotifyOperatorInteraction();
        Assert.False(chat.Control.IsPaused);
        await chat.RunAsync("Continue testing", (_, _) => { }, CancellationToken.None);
        Assert.False(chat.Control.IsPaused);
        await chat.RunAsync("Next task", (_, _) => { }, CancellationToken.None);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task OperatorCanInteractWhileAiRemainsPaused()
    {
        var control = new RunControl();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await control.PauseAsync(timeout.Token);
        var aiExecuted = false;
        var ai = control.ActAsync(() => { aiExecuted = true; return Task.FromResult(1); }, timeout.Token);
        var operatorExecuted = false;
        await control.OperatorActAsync(() => { operatorExecuted = true; return Task.CompletedTask; }, timeout.Token);
        Assert.True(operatorExecuted); Assert.True(control.IsPaused); Assert.False(aiExecuted);
        control.Resume(); await ai; Assert.True(aiExecuted);
    }

    [Fact]
    public async Task OperatorInputGoesStraightThroughWhileTheBotRunsSomethingElse()
    {
        // A bot's shell command can run for 150 s; the person's clicks mustn't wait for it.
        var control = new RunControl();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bash = control.ActAsync(() => finish.Task, timeout.Token, usesInput: GuestTools.UsesInput("bash"));
        var operatorExecuted = false;
        await control.OperatorActAsync(() => { operatorExecuted = true; return Task.CompletedTask; }, timeout.Token);
        Assert.True(operatorExecuted); Assert.False(bash.IsCompleted); Assert.False(control.IsPaused);
        finish.SetResult(1); await bash;
    }

    [Fact]
    public async Task TheBotsInputToolWaitsForThePersonsGesture()
    {
        var control = new RunControl();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gesture = control.OperatorActAsync(async () => { held.SetResult(); await release.Task; }, timeout.Token);
        await held.Task;
        var clicked = false;
        var click = control.ActAsync(() => { clicked = true; return Task.FromResult(1); }, timeout.Token, usesInput: GuestTools.UsesInput("cu_click"));
        await Task.Delay(100, timeout.Token);
        Assert.False(clicked);
        release.SetResult(); await gesture; await click;
        Assert.True(clicked);
    }

    [Fact]
    public async Task OperatorInputWaitsForTheBotsClickWithoutAutomaticallyPausing()
    {
        var control = new RunControl();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ai = control.ActAsync(() => finish.Task, timeout.Token, usesInput: GuestTools.UsesInput("cu_click"));
        var operatorExecuted = false;
        var input = control.OperatorActAsync(() => { operatorExecuted = true; return Task.CompletedTask; }, timeout.Token);
        Assert.False(operatorExecuted); Assert.False(control.IsPaused);
        finish.SetResult(1); await ai; await input;
        Assert.True(operatorExecuted); Assert.False(control.IsPaused);
        Assert.Equal(2, await control.ActAsync(() => Task.FromResult(2), timeout.Token));
    }

    [Theory]
    [InlineData(1280, 800)]
    [InlineData(824, 700)]
    [InlineData(500, 350)]
    public void BothPointerMappingsReachAllFourCorners(double width, double height)
    {
        var size = new Size(width, height);
        foreach (var point in new[] { new Point(0, 0), new Point(1279, 0), new Point(0, 799), new Point(1279, 799) })
        {
            var view = DesktopSurface.ToView(point, size);
            Assert.Equal(point, DesktopSurface.ToGuest(view, size));
        }
        Assert.Equal(32767, GuestComputer.AbsoluteCoordinate(1279, 1280));
        Assert.Equal(32767, GuestComputer.AbsoluteCoordinate(799, 800));
        Assert.Equal(new Automaton.Core.Services.ComputerUse.ScreenPoint(1279, 799), GuestComputer.ClampPoint(new(1280, 800)));
    }

    [Fact]
    public async Task SessionRoundTripRestoresConversationImagesDraftAndPendingGuidance()
    {
        var folder = Path.Combine(Path.GetTempPath(), "personabot-session-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "session.json");
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var state = new SessionState
        {
            SnapshotTag = GuestNames.NewCheckpointTag(), CpuCount = 4, MemoryMb = 4096, Draft = "Draft to keep", Attachment = [1, 2, 3],
            History = [new Message { Role = "user", Content = "Original task" }, new Message { Role = "assistant", Content = "Original answer" }],
            PendingInstructions = [TestingChat.CreateInstruction("Keep this guidance", [1, 2, 3])],
            Transcript = [new TranscriptEntry("You", "Original task", null, DateTimeOffset.Now)], Interrupted = true, AiPaused = true
        };
        try
        {
            SessionStore.Save(state, path);
            var loaded = SessionStore.Load(path)!;
            Assert.Equal(state.SnapshotTag, loaded.SnapshotTag); Assert.Equal(state.Draft, loaded.Draft); Assert.Equal(state.Attachment, loaded.Attachment);
            Assert.True(loaded.AiPaused);
            Assert.Equal(state.Transcript[0].Time, loaded.Transcript[0].Time);
            using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, new CallbackProvider((messages, _) =>
            {
                Assert.Contains(messages, m => m.Content == "Original task");
                Assert.Contains(messages, m => m.Content == "Original answer");
                Assert.Contains(messages, m => m.Content.Contains("Keep this guidance") && m.Attachments.Count == 1);
                Assert.Contains(messages, m => m.Content.Contains("QEMU with TCG"));
                return Task.FromResult(new AIResponse { Text = "Resumed" });
            }));
            chat.Restore(loaded);
            await chat.RunAsync("Continue", (_, _) => { }, CancellationToken.None);
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(folder)) Directory.Delete(folder); }
    }

    [Fact]
    public async Task TurnLimitCanRunBeyondSixtyAndReportsConfiguredLimit()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var provider = new CallbackProvider((messages, call) => Task.FromResult(messages[^1].Content == TestingChat.TurnLimitInstruction(65)
            // At the limit the bot reports; a tool it still asks for is not run.
            ? new AIResponse { Text = "Checked the basket; the totals are right.", ToolCalls = [new() { Id = "late", Tool = "bash", Arguments = """{"command":"touch /tmp/should-not-run"}""" }] }
            : new AIResponse { ToolCalls = [new() { Id = "limit-" + call, Tool = "unavailable-fixture-tool", Arguments = "{}" }] }));
        using var chat = new TestingChat(new Settings { Model = "fixture", MaxModelTurns = 65 }, tools, provider);
        var output = new List<(string Role, string Text)>();
        await chat.RunAsync("Continue testing", (role, text) => output.Add((role, text)), CancellationToken.None);
        Assert.Equal(66, provider.Calls);
        Assert.Equal(("PersonaBot", "Checked the basket; the totals are right."), output[^2]);
        Assert.StartsWith("Paused after 65 model turns.", output[^1].Text);
        Assert.DoesNotContain(output, o => o.Role == "Tool" && o.Text == "bash");
        Assert.Equal(300, new Settings().MaxModelTurns);
    }
    [Fact]
    public void ThinkingPreferenceSurvivesReloadAndOffDoesNotLeakIntoLaterRequests()
    {
        var settings = new Settings { Model = "fixture" };
        Assert.Empty(settings.CreateProviderConfig().RequestParameters);
        settings.ReasoningEffort = "none";
        var off = settings.CreateProviderConfig().RequestParameters;
        Assert.Equal(0, off["reasoning_budget_tokens"].GetInt32());
        Assert.False(off["chat_template_kwargs"].GetProperty("enable_thinking").GetBoolean());
        settings.ReasoningEffort = "high"; settings.Verbosity = "verbose";
        var reloaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        var high = reloaded.CreateProviderConfig().RequestParameters;
        Assert.Equal("high", high["reasoning_effort"].GetString());
        Assert.True(high["chat_template_kwargs"].GetProperty("enable_thinking").GetBoolean());
        Assert.False(high.ContainsKey("reasoning_budget_tokens"));
        Assert.Equal("verbose", reloaded.Verbosity);
        reloaded.ReasoningEffort = null;
        Assert.Empty(reloaded.CreateProviderConfig().RequestParameters);
    }

    [Fact]
    public void CustomThinkingLevelsPersistAndExcludeUnsupportedEffort()
    {
        var settings = new Settings { ReasoningEffort = "low" };
        settings.SetThinkingLevels("None, HIGH, max, high");
        Assert.Null(settings.ReasoningEffort);
        var reloaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(new[] { "none", "high", "max" }, reloaded.ThinkingLevels);
        reloaded.ReasoningEffort = "low"; // A preference from before the ladder changed.
        Assert.Empty(reloaded.CreateProviderConfig().RequestParameters);
        reloaded.ReasoningEffort = "max";
        Assert.Equal("max", reloaded.CreateProviderConfig().RequestParameters["reasoning_effort"].GetString());
        Assert.Throws<ArgumentException>(() => reloaded.SetThinkingLevels("none, hgh, max"));
        Assert.Equal("max", reloaded.EffectiveThinkingEffort);
    }

    [Fact]
    public async Task VerbosityChangesApplyToNextRequestWithoutKeepingOldInstructions()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var settings = new Settings { Model = "fixture", Verbosity = "terse" };
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages.Where(m => m.Role == "system")).Content;
            if (call == 1) { Assert.Contains("[Reply length: terse]", system); settings.Verbosity = "verbose"; }
            if (call == 2) { Assert.Contains("[Reply length: verbose]", system); Assert.DoesNotContain("[Reply length: terse]", system); settings.Verbosity = null; }
            if (call == 3) { Assert.DoesNotContain("[Reply length:", system); return Task.FromResult(new AIResponse { Text = "Done" }); }
            return Task.FromResult(new AIResponse { ToolCalls = [new() { Id = "fixture-" + call, Tool = "unavailable-fixture-tool", Arguments = "{}" }] });
        });
        using var chat = new TestingChat(settings, tools, provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await chat.RunAsync("Test preferences", (_, _) => { }, timeout.Token);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public void ExportedImageContainsTheInkOverTheOriginalFrame()
    {
        using var original = new System.Drawing.Bitmap(1280, 800);
        using (var graphics = System.Drawing.Graphics.FromImage(original)) graphics.Clear(System.Drawing.Color.Navy);
        using var input = new MemoryStream(); original.Save(input, System.Drawing.Imaging.ImageFormat.Png);
        var png = DesktopSurface.RenderAnnotatedPng(input.ToArray(), new IReadOnlyList<Point>[] { new Point[] { new(100, 200), new(300, 200) }, new Point[] { new(400, 400) } });
        using var result = new System.Drawing.Bitmap(new MemoryStream(png));
        Assert.Equal(System.Drawing.Color.HotPink.ToArgb(), result.GetPixel(200, 200).ToArgb());
        Assert.Equal(System.Drawing.Color.HotPink.ToArgb(), result.GetPixel(400, 400).ToArgb());
        Assert.Equal(System.Drawing.Color.Navy.ToArgb(), result.GetPixel(20, 20).ToArgb());
    }
    [Fact]
    public async Task PauseWaitsForActiveActionAndHoldsNextActionUntilResumed()
    {
        var control = new RunControl();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = control.ActAsync(() => { started.SetResult(); return finish.Task; }, timeout.Token);
        await started.Task;
        var pause = control.PauseAsync(timeout.Token);
        Assert.True(control.IsPaused);
        Assert.False(pause.IsCompleted);
        var executed = false;
        var next = control.ActAsync(() => { executed = true; return Task.FromResult(2); }, timeout.Token);
        finish.SetResult(1); await first; await pause;
        Assert.False(executed);
        control.Resume();
        Assert.Equal(2, await next);
    }

    [Fact]
    public async Task StopCancelsAWaitingPausedTurn()
    {
        var control = new RunControl();
        await control.PauseAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var waiting = control.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Theory]
    [InlineData(640, 400, 1280, 800, 640, 400)]
    [InlineData(400, 400, 800, 800, 640, 400)]
    [InlineData(800, 250, 1600, 500, 640, 400)]
    public void PointerCoordinatesAccountForLetterboxing(double x, double y, double w, double h, double expectedX, double expectedY)
    {
        var point = DesktopSurface.ToGuest(new Point(x, y), new Size(w, h));
        Assert.NotNull(point);
        Assert.Equal(expectedX, point.Value.X, 5); Assert.Equal(expectedY, point.Value.Y, 5);
    }

    [Fact]
    public void LetterboxMarginsDoNotSendGuestInput() => Assert.Null(DesktopSurface.ToGuest(new Point(20, 20), new Size(800, 800)));

    [Fact]
    public async Task AnnotationReachesProviderAsUserImageAndSupersedesPendingTools()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=");
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AIResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CallbackProvider(async (messages, call) =>
        {
            if (call == 1) { requested.SetResult(); return await response.Task; }
            var annotation = Assert.Single(messages.Where(m => m.Attachments.Count > 0));
            Assert.Equal("user", annotation.Role);
            Assert.Contains("Inspect this button", annotation.Content);
            var image = Assert.Single(annotation.Attachments);
            Assert.Equal("image/png", image.MediaType); Assert.Equal(png, Convert.FromBase64String(image.Base64Data!));
            Assert.Equal(2, messages.Count(m => m.Role == "tool" && m.Content.Contains("skipped")));
            // Tool results must precede the new user image, so both provider schemas stay valid.
            Assert.True(messages.FindLastIndex(m => m.Role == "tool") < messages.IndexOf(annotation));
            return new AIResponse { Text = "Reviewed annotation" };
        });
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = chat.RunAsync("Test this", (_, _) => { }, timeout.Token);
        await requested.Task;
        await chat.Control.PauseAsync(timeout.Token);
        chat.QueueInstruction("Inspect this button", png);
        response.SetResult(new AIResponse { ToolCalls = [new() { Id = "one", Tool = "bash", Arguments = "{}" }, new() { Id = "two", Tool = "cu_click", Arguments = "{}" }] });
        Assert.False(run.IsCompleted);
        chat.Control.Resume(); await run;
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task PausedProviderResponseIsNotEmittedUntilResume()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AIResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, new CallbackProvider(async (_, _) => { requested.SetResult(); return await response.Task; }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var emitted = false;
        var run = chat.RunAsync("Test", (_, _) => emitted = true, timeout.Token);
        await requested.Task; await chat.Control.PauseAsync(timeout.Token);
        response.SetResult(new AIResponse { Text = "Done" });
        Assert.False(emitted); Assert.False(run.IsCompleted);
        chat.Control.Resume(); await run; Assert.True(emitted);
    }

    private sealed class CallbackProvider(Func<List<Message>, int, Task<AIResponse>> callback) : IAIProvider
    {
        public string Id => "workspace-fixture";
        public int Calls { get; private set; }
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null) => callback(messages, ++Calls);
    }
}
