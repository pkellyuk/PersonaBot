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
    public async Task RememberFiltersByTranscriptTimeAndOptionalText()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        var coder = new Persona { Id = "coder", Name = "Coder", ProjectId = Guid.NewGuid().ToString("N") };
        tools.EnableChatMemory(() => new Dictionary<string, Persona> { [coder.ProjectId] = coder });
        var store = new ChatStore(coder.ProjectId);
        var source = store.ActiveId;
        var current = store.Create().Id;
        var start = new DateTimeOffset(2025, 6, 2, 14, 30, 0, TimeSpan.FromHours(1));
        store.Save(source, new SessionState
        {
            Transcript =
            [
                new("You", "quartz before", null, start.AddTicks(-1)),
                new("You", "quartz at start", null, start),
                new("PersonaBot", "met the deadline", null, start.ToUniversalTime().AddMinutes(14)),
                new("Tool", "quartz hidden output", null, start.AddMinutes(14)),
                new("PersonaBot", "quartz at end", null, start.AddMinutes(15))
            ]
        });
        store.Save(current, new SessionState { Transcript = [new("You", "quartz current", null, start)] });

        async Task<JsonDocument> Recall(string arguments)
        {
            var result = await tools.ExecuteAsync("remember", arguments, CancellationToken.None, chatId: current);
            var output = Assert.IsType<string>(result.Output);
            return JsonDocument.Parse(output[(output.IndexOf('\n') + 1)..]);
        }

        using var range = await Recall("""{"from":"2025-06-02T13:30:00Z","to":"2025-06-02T14:45+01:00"}""");
        Assert.Equal(3, range.RootElement.GetArrayLength());
        Assert.Equal("met the deadline", range.RootElement[0].GetProperty("excerpt").GetString());
        Assert.Equal(start, range.RootElement[1].GetProperty("time").GetDateTimeOffset());
        Assert.Equal("Coder", range.RootElement[0].GetProperty("speaker").GetString());
        Assert.Contains(range.RootElement.EnumerateArray(), result => result.GetProperty("chatId").GetString() == current);

        using var filtered = await Recall("""{"query":"QUARTZ","from":"2025-06-02T13:30:00Z","to":"2025-06-02T13:45Z"}""");
        Assert.Equal(new[] { "quartz at start", "quartz current" }, filtered.RootElement.EnumerateArray()
            .Select(result => result.GetProperty("excerpt").GetString()).Order().ToArray());

        using var chats = await Recall("""{"mode":"chats","from":"2025-06-02T13:30:00Z","to":"2025-06-02T13:45Z"}""");
        Assert.Equal(2, chats.RootElement.GetArrayLength());
        Assert.Equal(source, chats.RootElement[0].GetProperty("chatId").GetString());
        Assert.Equal(2, chats.RootElement[0].GetProperty("matchingMessages").GetInt32());
        Assert.Equal(current, chats.RootElement[1].GetProperty("chatId").GetString());
        Assert.True(chats.RootElement[1].GetProperty("current").GetBoolean());

        var firstPage = await tools.ExecuteAsync("remember",
            $$"""{"mode":"read","chatId":"{{source}}","speaker":"user","maxResults":1}""",
            CancellationToken.None, chatId: current);
        Assert.Contains("1 of 2 matching messages", firstPage.Output);
        Assert.Contains("Next offset: 1.", firstPage.Output);
        using var nextPage = await Recall($$"""{"mode":"read","chatId":"{{source}}","speaker":"user","offset":1}""");
        var entry = Assert.Single(nextPage.RootElement.EnumerateArray());
        Assert.Equal("quartz at start", entry.GetProperty("excerpt").GetString());
        Assert.Equal(1, entry.GetProperty("position").GetInt32());
        using var resumed = await Recall($$"""{"mode":"read","chatId":"{{source}}","startPosition":4}""");
        Assert.Equal("quartz at end", Assert.Single(resumed.RootElement.EnumerateArray()).GetProperty("excerpt").GetString());

        var empty = await tools.ExecuteAsync("remember",
            $$"""{"chatId":"{{source}}","from":"2020-01-01","to":"2020-01-02"}""",
            CancellationToken.None, chatId: current);
        Assert.Contains("No matches for these filters.", empty.Output);
        Assert.Contains("Saved transcript in scope: 1 chats, 4 messages", empty.Output);
        Assert.Contains("2025-06-02", empty.Output);

        var rename = await tools.ExecuteAsync("remember",
            $$"""{"mode":"rename","chatId":"{{source}}","title":"Quartz delivery findings"}""",
            CancellationToken.None, chatId: current);
        Assert.Equal("Chat renamed", rename.Title);
        using var renamed = await Recall($$"""{"mode":"chats","chatId":"{{source}}"}""");
        Assert.Equal("Quartz delivery findings", Assert.Single(renamed.RootElement.EnumerateArray()).GetProperty("chat").GetString());

        var midnight = new DateTimeOffset(new DateTime(2025, 6, 3));
        store.Save(source, new SessionState
        {
            Transcript =
            [
                new("You", "previous day", null, midnight.AddTicks(-1)),
                new("PersonaBot", "local day", null, midnight),
                new("You", "next day", null, new DateTimeOffset(new DateTime(2025, 6, 4)))
            ]
        });
        using var day = await Recall("""{"from":"2025-06-03","to":"2025-06-03"}""");
        Assert.Equal("local day", Assert.Single(day.RootElement.EnumerateArray()).GetProperty("excerpt").GetString());
    }

    [Fact]
    public async Task RememberAttributesOtherBotsAndStopsRecallingClearedChats()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        var admin = new Persona { Id = "admin", Name = "Admin Helper", ProjectId = Guid.NewGuid().ToString("N") };
        var coder = new Persona { Id = "coder", Name = "Coder", ProjectId = Guid.NewGuid().ToString("N") };
        tools.EnableChatMemory(() => new[] { admin, coder }.ToDictionary(bot => bot.ProjectId));
        var current = new ChatStore(admin.ProjectId);
        var earlier = new ChatStore(coder.ProjectId);
        var unrelated = new ChatStore(Guid.NewGuid().ToString("N"));
        var chat = earlier.ActiveId;
        current.Save(current.ActiveId, new SessionState { History = [new Message { Role = "user", Content = "quartz current" }] });
        unrelated.Save(unrelated.ActiveId, new SessionState { History = [new Message { Role = "user", Content = "quartz unrelated" }] });
        earlier.Save(chat, new SessionState
        {
            History =
            [
                new Message { Role = "user", Content = "quartz request" },
                new Message { Role = "assistant", Content = "quartz result" },
                new Message { Role = "system", Content = "quartz private system prompt" }
            ]
        });
        earlier.Rename(chat, "Build findings");

        Task<ToolResult> RecallAsync(string arguments) =>
            tools.ExecuteAsync("remember", arguments, CancellationToken.None, chatId: current.ActiveId);

        var recall = await RecallAsync("""{"query":"quartz"}""");
        using var excerpts = JsonDocument.Parse(recall.Output![(recall.Output!.IndexOf('\n') + 1)..]);
        Assert.Equal(2, excerpts.RootElement.GetArrayLength());
        Assert.All(excerpts.RootElement.EnumerateArray(), excerpt =>
        {
            Assert.Equal("Coder", excerpt.GetProperty("bot").GetString());
            Assert.Equal("Build findings", excerpt.GetProperty("chat").GetString());
            Assert.Equal(chat, excerpt.GetProperty("chatId").GetString());
            Assert.Contains(excerpt.GetProperty("speaker").GetString(), new[] { "User", "Coder" });
        });
        Assert.Equal("No matching chats", (await RecallAsync("""{"query":"quartz","bot":"Admin Helper"}""")).Title);
        var ftsPage = await RecallAsync("""{"query":"quartz","maxResults":1,"offset":1}""");
        Assert.Contains("1 of 2 matching messages, offset 1", ftsPage.Output);
        var speaker = await RecallAsync("""{"query":"quartz","speaker":"bot"}""");
        Assert.Contains("1 of 1 matching messages", speaker.Output);
        Assert.Contains("quartz result", speaker.Output);
        earlier.Clear(chat);
        Assert.Equal("No matching chats", (await RecallAsync("""{"query":"quartz"}""")).Title);
    }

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
        string[] modes = ["terse", "verbose", "normal", "human"];
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages.Where(m => m.Role == "system")).Content;
            var mode = modes[call - 1];
            Assert.Contains($"[Reply length: {mode}]", system);
            Assert.Contains("PersonaBot sets this mode for the current request.", system);
            foreach (var other in modes.Where(other => other != mode))
                Assert.DoesNotContain($"[Reply length: {other}]", system);
            if (call == modes.Length) return Task.FromResult(new AIResponse { Text = "Done" });
            settings.Verbosity = modes[call] == "human" ? null : modes[call];
            return Task.FromResult(new AIResponse { ToolCalls = [new() { Id = "fixture-" + call, Tool = "unavailable-fixture-tool", Arguments = "{}" }] });
        });
        using var chat = new TestingChat(settings, tools, provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await chat.RunAsync("Test preferences", (_, _) => { }, timeout.Token);
        Assert.Equal(modes.Length, provider.Calls);
    }

    [Theory]
    [InlineData(null, "human")]
    [InlineData("human", "human")]
    [InlineData("terse", "terse")]
    [InlineData("normal", "normal")]
    [InlineData("verbose", "verbose")]
    public void ReplyVerbositySurvivesSettingsRoundTrip(string? saved, string expected)
    {
        var settings = saved == null ? JsonSerializer.Deserialize<Settings>("{}")! : new Settings { Verbosity = saved };
        var reloaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(saved, reloaded.Verbosity);
        Assert.Equal(expected, ReplyVerbosity.Display(reloaded.Verbosity));
        Assert.Contains(expected, ReplyVerbosity.Options);
    }

    [Fact]
    public async Task SafeModeFollowsTheChatAcrossModelRequestsAndReopening()
    {
        var settings = new Settings { Model = "fixture" };
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages, message => message.Role == "system").Content;
            if (call is 2 or 5)
            {
                Assert.Contains("Safe mode is OFF", system);
                Assert.Contains("wait for their explicit approval", system);
                Assert.DoesNotContain("Treat source data and connected accounts as read-only", system);
            }
            else
            {
                Assert.Contains("Safe mode is ON", system);
                Assert.Contains("Treat source data and connected accounts as read-only", system);
                Assert.Contains("install applications and change operating system or application settings inside the PersonaBot VM", system);
                Assert.DoesNotContain("Safe mode is OFF", system);
            }
            return Task.FromResult(new AIResponse { Text = "Done." });
        });
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        using var chat = new TestingChat(settings, tools, provider) { ChatProjectId = "project", ChatId = "original" };
        using var other = new TestingChat(settings, tools, provider) { ChatProjectId = "project", ChatId = "other" };
        using var otherProject = new TestingChat(settings, tools, provider) { ChatProjectId = "other-project", ChatId = "original" };

        await chat.RunAsync("Read the inbox", (_, _) => { }, CancellationToken.None);
        settings.SetChatSafeMode("project", "original", enabled: false);
        await chat.RunAsync("Draft a reply", (_, _) => { }, CancellationToken.None);
        await other.RunAsync("Read a different inbox", (_, _) => { }, CancellationToken.None);
        await otherProject.RunAsync("Read the project inbox", (_, _) => { }, CancellationToken.None);
        using var reopened = new TestingChat(settings, tools, provider) { ChatProjectId = "project", ChatId = "original" };
        await reopened.RunAsync("Draft a second reply", (_, _) => { }, CancellationToken.None);
        settings.SetChatSafeMode("project", "original", enabled: true);
        await reopened.RunAsync("Summarise the inbox", (_, _) => { }, CancellationToken.None);

        Assert.Equal(6, provider.Calls);
    }

    [Fact]
    public async Task SafeModeStartsOnEvenWhenItWasOffInThePreviousSession()
    {
        var settings = new Settings();
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        using var chat = new TestingChat(settings, tools) { ChatProjectId = "project", ChatId = "chat" };
        Assert.True(chat.SafeModeEnabled);
        settings.SetChatSafeMode("project", "chat", enabled: false);
        Assert.False(chat.SafeModeEnabled);

        var json = JsonSerializer.Serialize(settings);
        var reloaded = JsonSerializer.Deserialize<Settings>(json)!;
        using var reopened = new TestingChat(reloaded, tools) { ChatProjectId = "project", ChatId = "chat" };
        Assert.True(reopened.SafeModeEnabled);
    }

    [Fact]
    public async Task TurningSafeModeBackOnSkipsToolsFromAnOutstandingOffRequest()
    {
        var settings = new Settings { Model = "fixture" };
        settings.SetChatSafeMode("project", "chat", enabled: false);
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages, message => message.Role == "system").Content;
            if (call == 1)
            {
                Assert.Contains("Safe mode is OFF", system);
                settings.SetChatSafeMode("project", "chat", enabled: true);
                return Task.FromResult(new AIResponse
                {
                    ToolCalls = [new ToolCallRequest { Id = "pending", Tool = "bash", Arguments = "{\"command\":\"echo pending\"}" }]
                });
            }

            Assert.Contains("Safe mode is ON", system);
            Assert.Contains(messages, message => message.Content.Contains("This pending action was skipped", StringComparison.Ordinal));
            return Task.FromResult(new AIResponse { Text = "Done." });
        });
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        using var chat = new TestingChat(settings, tools, provider) { ChatProjectId = "project", ChatId = "chat" };

        await chat.RunAsync("Read the inbox", (_, _) => { }, CancellationToken.None);

        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task GreetingPromptUsesConfirmedVoiceContextOnlyForTheCurrentTurn()
    {
        const string greeting = "Hello, can you hear me?";
        const string confirmation = "The person's latest message includes speech PersonaBot transcribed from their microphone.";
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages, message => message.Role == "system").Content;
            Assert.Contains("Yes, I can hear you.", system);
            Assert.Contains("Yes, I got your message.", system);
            Assert.Contains("request normally", system);
            Assert.Contains("cannot directly listen to the raw audio or assess sound quality", system);
            Assert.Equal(call == 1, system.Contains(confirmation, StringComparison.Ordinal));
            Assert.Equal(greeting, messages[^1].Content);
            return Task.FromResult(new AIResponse { Text = call == 1 ? "Yes, I can hear you." : "Yes, I got your message." });
        });
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider);
        var replies = new List<string>();
        void Emit(string role, string text) { if (role == "PersonaBot") replies.Add(text); }

        await chat.RunAsync(greeting, Emit, CancellationToken.None, fromVoice: true);
        await chat.RunAsync(greeting, Emit, CancellationToken.None);

        Assert.Equal(["Yes, I can hear you.", "Yes, I got your message."], replies);
        var state = new SessionState();
        chat.Capture(state);
        Assert.All(state.History.Where(message => message.Role == "user"), message => Assert.Equal(greeting, message.Content));
    }

    [Theory]
    [InlineData("Yes, I can hear you.")]
    [InlineData("Hi!")]
    [InlineData("Hi! Yes, I can hear you.")]
    [InlineData("Yes, I got your message.")]
    public async Task HumanSpeechPreservesABriefAcknowledgement(string acknowledgement)
    {
        var provider = new CallbackProvider((_, _) => throw new InvalidOperationException("The greeting needs no summary."));

        Assert.Equal(acknowledgement, await ReplySpeech.SummarizeAsync(
            new Settings { Model = "fixture" }, acknowledgement, CancellationToken.None, provider));
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task HumanSpeaksTheMeaningWhileTheChatKeepsTheExactReply()
    {
        const string written = "The directory `/srv/documents` is `drwxrwxrwx`. The exact mode is `0777`.\n\n```text\nstat: mode 0777\n```";
        const string spoken = "Everyone can read, write and enter that directory.";
        var provider = new CallbackProvider((messages, call) =>
        {
            var system = Assert.Single(messages, message => message.Role == "system");
            if (call == 1)
            {
                Assert.Contains("[Reply length: human]", system.Content);
                return Task.FromResult(new AIResponse { Text = written });
            }
            Assert.Equal(written, messages[1].Content);
            Assert.Contains("main result, conclusion, question, or next action", system.Content);
            Assert.Contains("one short, natural sentence", system.Content);
            Assert.Contains("permission", system.Content);
            return Task.FromResult(new AIResponse { Text = $"“{spoken} The exact permissions are in the chat.”" });
        });
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var settings = new Settings { Model = "fixture" };
        using var chat = new TestingChat(settings, tools, provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var replies = new List<string>();
        await chat.RunAsync("What do those permissions mean?", (role, text) =>
        {
            if (role == "PersonaBot") replies.Add(text);
        }, timeout.Token);

        Assert.Equal(spoken, await ReplySpeech.SummarizeAsync(settings, Assert.Single(replies), timeout.Token, provider));
        Assert.Equal(written, Assert.Single(replies));
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("The mode is drwxrwxrwx.")]
    [InlineData("They have rwx permissions.")]
    [InlineData("The mode is 0777.")]
    [InlineData("See /srv/documents.")]
    [InlineData("The details are in the chat.")]
    [InlineData("See the exact commands in the chat.")]
    [InlineData("Run ls.")]
    public async Task UnusableHumanSummaryFallsBackToASafeSentenceOrSilence(string? modelText)
    {
        var provider = new CallbackProvider((_, _) => Task.FromResult(new AIResponse { Text = modelText }));
        Assert.Null(await ReplySpeech.SummarizeAsync(
            new Settings { Model = "fixture" }, "Run `chmod 0777 /srv/documents`.", CancellationToken.None, provider));
        const string conclusion = "Everyone can read, write and enter that directory.";
        var written = $"# Permissions\n\nRun `chmod 0777 /srv/documents`. **{conclusion}**\n\n```text\nstat: mode 0777\n```";
        Assert.Equal(conclusion, await ReplySpeech.SummarizeAsync(
            new Settings { Model = "fixture" }, written, CancellationToken.None, provider));
    }

    [Theory]
    [InlineData("**The job finished in\n3.5 seconds**", "The job finished in 3.5 seconds.")]
    [InlineData("- All 149 tests passed.", "All 149 tests passed.")]
    [InlineData("The details are in the chat. The job has finished.", "The job has finished.")]
    public async Task HumanSpeechAcceptsCommonProseFormatting(string modelText, string expected)
    {
        var provider = new CallbackProvider((_, _) => Task.FromResult(new AIResponse { Text = modelText }));
        Assert.Equal(expected, await ReplySpeech.SummarizeAsync(
            new Settings { Model = "fixture" }, "The job has finished.", CancellationToken.None, provider));
    }

    [Fact]
    public async Task FailedHumanSummaryFallsBackAndUserCancellationPropagates()
    {
        var failed = new CallbackProvider((_, _) => throw new HttpRequestException("Unavailable"));
        Assert.Equal("The directory is ready.", await ReplySpeech.SummarizeAsync(
            new Settings { Model = "fixture" }, "The directory is ready. See `/srv/documents`.", CancellationToken.None, failed));

        using var stop = new CancellationTokenSource();
        var pending = new TaskCompletionSource<AIResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new CallbackProvider((_, _) => pending.Task);
        var speech = ReplySpeech.SummarizeAsync(new Settings { Model = "fixture" }, "Written reply", stop.Token, waiting);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => speech);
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
