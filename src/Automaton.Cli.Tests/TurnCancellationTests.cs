using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Extensions.DependencyInjection;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TurnCancellationTests : IDisposable
{
    private readonly AppShell _shell;
    private readonly CliTurnCoordinator _turns = new();
    private readonly SynchronizationContext? _testContext = SynchronizationContext.Current;

    public TurnCancellationTests()
    {
        TuiApplication.Init(new FakeDriver());
        _shell = new AppShell();
        _shell.InitializeUi();
        Pump();
        // The production worker runs outside the terminal synchronization
        // context. Tests pump the FakeDriver explicitly rather than Run().
        SynchronizationContext.SetSynchronizationContext(_testContext);
    }

    public void Dispose()
    {
        _shell.Dispose();
        TuiApplication.Shutdown();
        SynchronizationContext.SetSynchronizationContext(_testContext);
    }

    [Fact]
    public async Task Stop_during_model_generation_does_not_turn_cancellation_into_a_null_response()
    {
        var entered = Signal();
        var calls = 0;
        var context = Context();
        var run = _turns.RunAsync(_shell.Chat, context, CancellationToken.None, async token =>
        {
            await CliApplication.RunModelRequestAsync(_shell.Chat, async (_, ct) =>
            {
                calls++;
                Assert.Equal(token, ct);
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new AIResponse();
            }, null, token);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Stop();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, calls);
        Assert.False(_shell.Chat.AssistantBusy);
        Assert.False(context.CancellationToken.CanBeCanceled);
    }

    [Fact]
    public async Task Busy_state_and_switch_exclusion_cover_tools_and_the_cancelled_turns_checkpoint()
    {
        var toolEntered = Signal();
        var saving = Signal();
        var finishSave = Signal();
        var tool = new WaitTool(toolEntered);
        var provider = new Provider((_, _) => Task.FromResult(new AIResponse
        {
            ToolCalls = [new ToolCallRequest { Id = "call-1", Tool = tool.Id, Arguments = "{}" }]
        }));
        var context = Context();
        var processor = Processor(provider, tool);
        var run = _turns.RunAsync(_shell.Chat, context, CancellationToken.None,
            token => processor.ProcessAsync(context, Hooks(provider), token), async () =>
            {
                Assert.True(context.CancellationToken.IsCancellationRequested);
                saving.TrySetResult();
                await finishSave.Task;
            });
        await toolEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(_shell.Chat.AssistantBusy);
        Assert.False(await _turns.TryActivateAsync(() => throw new Exception("Must not switch during tools"), CancellationToken.None));

        Stop();
        await saving.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(_shell.Chat.AssistantBusy);
        Assert.False(await _turns.TryActivateAsync(() => Task.CompletedTask, CancellationToken.None));
        finishSave.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, provider.Calls);
        Assert.False(tool.FinishedNormally);
        Assert.True(await _turns.TryActivateAsync(() => Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public async Task Application_shutdown_interrupts_the_processors_retry_delay_without_another_request()
    {
        using var shutdown = new CancellationTokenSource();
        var retrying = Signal();
        var provider = new Provider((_, _) => Task.FromResult<AIResponse>(null!));
        var context = Context();
        var hooks = Hooks(provider);
        hooks.NullResponseRetryDelay = TimeSpan.FromMinutes(1);
        hooks.OnTurnIncomplete = _ => retrying.TrySetResult();
        var run = _turns.RunAsync(_shell.Chat, context, shutdown.Token,
            token => Processor(provider).ProcessAsync(context, hooks, token));
        await retrying.Task.WaitAsync(TimeSpan.FromSeconds(3));

        shutdown.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_during_compaction_preserves_the_transcript_instead_of_committing_a_fallback(bool shorthand)
    {
        var entered = Signal();
        var context = Context();
        context.Messages.AddRange(Enumerable.Range(0, 12).Select(i => new Message
        {
            Role = i % 2 == 0 ? "user" : "assistant", Content = new string((char)('a' + i), 1500)
        }));
        var original = context.Messages.ToArray();
        var run = _turns.RunAsync(_shell.Chat, context, CancellationToken.None, async token =>
        {
            _shell.Chat.SetCompactionInProgress(true);
            try
            {
                await CliContextCompactor.CompactAsync(context, new ConversationCompressionSettings { RecentMessagesToKeep = 2 },
                    shorthand, true, async (_, _, _, _, ct) =>
                    {
                        entered.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        return "summary";
                    }, token);
            }
            finally
            {
                _shell.Chat.SetCompactionInProgress(false);
            }
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Pump();
        var escape = new View.KeyEventEventArgs(new KeyEvent(Key.Esc, new KeyModifiers()));
        Assert.True(_shell.Chat.HandleDialogKeys(escape));
        Assert.True(_shell.Chat.HandleDialogKeys(new View.KeyEventEventArgs(new KeyEvent(Key.Esc, new KeyModifiers()))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(original, context.Messages);
    }

    [Fact]
    public async Task Successful_compaction_generates_only_once_and_commits_after_generation()
    {
        var context = Context();
        context.Messages.AddRange(Enumerable.Range(0, 10).Select(i => new Message { Role = "user", Content = new string('x', 1500) }));
        var calls = 0;

        var result = await CliContextCompactor.CompactAsync(context, new ConversationCompressionSettings { RecentMessagesToKeep = 2 },
            false, true, (_, _, _, _, _) => { calls++; return Task.FromResult<string?>("Keep the selected project and completed changes."); }, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal(1, calls);
        Assert.True(context.Messages.Count < 12);
        Assert.Contains("Keep the selected project", context.Messages[0].Content);
    }

    [Fact]
    public async Task Turn_ownership_and_checkpointing_wait_for_escaped_managed_work_to_cancel_and_drain()
    {
        var entered = Signal(); var stopping = Signal(); var release = Signal(); var saved = false; var context = Context();
        Task<AIResponse>? escaped = null;
        var provider = CliBudgetedProvider.Wrap(new CallbackProvider(async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return new(); }
            finally { stopping.TrySetResult(); await release.Task; }
        }));
        var run = _turns.RunAsync(_shell.Chat, context, default, async token =>
        {
            escaped = provider.GenerateResponseAsync([], [], "fixture", cancellationToken: token);
            await entered.Task;
        }, () => { saved = true; return Task.CompletedTask; });
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(3)); var drained = _turns.DrainAsync();
        Assert.False(drained.IsCompleted); Assert.False(saved);
        release.SetResult(); await Assert.ThrowsAsync<InvalidOperationException>(() => run); await drained;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => escaped!); Assert.True(saved);
    }

    private sealed class CallbackProvider(Func<CancellationToken, Task<AIResponse>> response) : IAIProvider
    {
        public string Id => "turn-budget-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null, int? maxTokens = null,
            CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null) => response(cancellationToken);
    }

    [Fact]
    public async Task Activation_and_starting_a_turn_cannot_overlap()
    {
        var switching = Signal();
        var finishSwitch = Signal();
        var turnStarted = false;
        var activation = _turns.TryActivateAsync(async () => { switching.TrySetResult(); await finishSwitch.Task; }, CancellationToken.None);
        await switching.Task;
        var turn = _turns.RunAsync(_shell.Chat, Context(), CancellationToken.None, _ => { turnStarted = true; return Task.CompletedTask; });
        Assert.False(turnStarted);

        finishSwitch.TrySetResult();

        Assert.True(await activation);
        await turn.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(turnStarted);
    }

    [Fact]
    public async Task Checkpoint_failure_releases_ownership_and_reports_the_failure()
    {
        await Assert.ThrowsAsync<IOException>(() => _turns.RunAsync(_shell.Chat, Context(), CancellationToken.None,
            _ => Task.CompletedTask, () => throw new IOException("Test save failed")));

        Assert.False(_shell.Chat.AssistantBusy);
        Assert.True(await _turns.TryActivateAsync(() => Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public async Task Permission_wait_is_cancelled_and_a_late_allow_cannot_approve_it()
    {
        using var cancellation = new CancellationTokenSource();
        var permission = _shell.Chat.RequestPermissionAsync("Run the test command", cancellation.Token);
        Pump();
        var allow = Descendants(TuiApplication.Top).OfType<Button>().Single(button => button.Text.ToString() == "Allow");

        cancellation.Cancel();
        Click(allow);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Pump();
        Assert.DoesNotContain(Descendants(TuiApplication.Top).OfType<Dialog>(), dialog => dialog.Title.ToString() == "Permission Request");
    }

    [Fact]
    public async Task Closing_input_resolves_an_uncancelled_permission_wait()
    {
        var permission = _shell.Chat.RequestPermissionAsync("Unanswered prompt");
        _shell.Chat.SignalInputLoopEnd();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Worker_shutdown_is_bounded_for_noncooperative_work()
    {
        var worker = Signal();
        var error = await Assert.ThrowsAsync<TimeoutException>(() => AppShell.AwaitWorkerShutdownAsync(worker.Task, TimeSpan.FromMilliseconds(20)));
        Assert.Contains("incomplete", error.Message);
        worker.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Question_returns_selected_labels_and_free_text(bool multiple)
    {
        var waiting = _shell.Chat.RequestQuestionAsync(new QuestionRequest
        {
            Question = "Pick a build target", MultiSelect = multiple,
            Options = [new QuestionChoice { Label = "CLI", Description = "Terminal" }, new QuestionChoice { Label = "Headless" }]
        });
        Pump();
        var dialog = Descendants(TuiApplication.Top).OfType<Dialog>().Single(view => view.Title.ToString() == "Question");
        Click(Descendants(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Submit"));
        Assert.False(waiting.IsCompleted); // no default approval/answer
        if (multiple) Descendants(dialog).OfType<CheckBox>().First().Checked = true;
        else Descendants(dialog).OfType<RadioGroup>().Single().SelectedItem = 0;
        Descendants(dialog).OfType<TextField>().Single().Text = "Build this";
        Click(Descendants(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Submit"));
        var response = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("Build this", response.Answer);
        Assert.Equal("CLI", Assert.Single(response.SelectedOptions));
        Assert.False(response.TimedOut);
        Pump();
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 24)]
    public async Task Permission_and_question_buttons_are_visible_below_the_overlay_content(int width, int height)
    {
        TuiApplication.Top.Width = width; TuiApplication.Top.Height = height;
        void Check(Dialog dialog)
        {
            TuiApplication.Top.LayoutSubviews();
            Assert.True(dialog.Frame.Width <= width); Assert.True(dialog.Frame.Height <= height);
            var buttons = Descendants(dialog).OfType<Button>().OrderBy(button => button.Frame.Top).ThenBy(button => button.Frame.X).ToArray();
            Assert.NotEmpty(buttons);
            for (var i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                Assert.True(button.Frame.Top >= button.SuperView!.Bounds.Height - 2);
                Assert.True(button.Frame.Right <= button.SuperView.Bounds.Width);
                Assert.True(button.Frame.Bottom <= button.SuperView.Bounds.Height);
                if (i > 0 && button.Frame.Top == buttons[i - 1].Frame.Top) Assert.True(button.Frame.Left >= buttons[i - 1].Frame.Right);
            }
        }
        var permission = _shell.Chat.RequestPermissionAsync("Allow the fixture action?"); Pump();
        var permissionDialog = Descendants(TuiApplication.Top).OfType<Dialog>().Single(view => view.Title.ToString() == "Permission Request");
        Check(permissionDialog);
        Click(Descendants(permissionDialog).OfType<Button>().Single(button => button.Text.ToString() == "Deny"));
        Assert.False(await permission.WaitAsync(TimeSpan.FromSeconds(3))); Pump();
        var question = _shell.Chat.RequestQuestionAsync(new QuestionRequest { Question = "A fixture question" }); Pump();
        var questionDialog = Descendants(TuiApplication.Top).OfType<Dialog>().Single(view => view.Title.ToString() == "Question");
        Check(questionDialog);
        Click(Descendants(questionDialog).OfType<Button>().Single(button => button.Text.ToString() == "Cancel question"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => question.WaitAsync(TimeSpan.FromSeconds(3))); Pump();
    }

    [Fact]
    public async Task Question_timeout_is_distinct_from_turn_cancellation_and_shutdown_cancels_queued_prompts()
    {
        var timeout = await _shell.Chat.RequestQuestionAsync(new QuestionRequest { Question = "Unanswered" },
            answerTimeout: TimeSpan.FromMilliseconds(25)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(timeout.TimedOut);
        Pump();
        var active = _shell.Chat.RequestQuestionAsync(new QuestionRequest { Question = "Active" });
        var queued = _shell.Chat.RequestPermissionAsync("Queued");
        Pump();
        _shell.Chat.SignalInputLoopEnd();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
        Pump();
    }

    [Fact]
    public async Task Peer_permission_cannot_use_local_full_permission_mode()
    {
        var local = _shell.Chat.RequestPermissionAsync("Local command");
        Pump();
        Click(Descendants(TuiApplication.Top).OfType<Button>().Single(button => button.Text.ToString() == "Full Permission"));
        Assert.True(await local.WaitAsync(TimeSpan.FromSeconds(3)));
        Pump();
        using var cancel = new CancellationTokenSource();
        var waiting = _shell.Chat.RequestPermissionAsync("Peer command", cancel.Token, allowAutoApproval: false);
        Pump();
        Assert.False(waiting.IsCompleted);
        var dialog = Descendants(TuiApplication.Top).OfType<Dialog>().Single(view => view.Title.ToString() == "Permission Request");
        Assert.DoesNotContain(Descendants(dialog).OfType<Button>(), button => button.Text.ToString() == "Full Permission");
        Click(Descendants(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Deny"));
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Question_owns_typing_and_escape_cancels_the_whole_turn()
    {
        using var turn = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(turn);
        var waiting = _shell.Chat.RequestQuestionAsync(new QuestionRequest { Question = "Type an answer" }, turn.Token);
        Pump();
        TuiApplication.Top.ProcessKey(new KeyEvent(Key.m, new KeyModifiers()));
        var dialog = Descendants(TuiApplication.Top).OfType<Dialog>().Single(view => view.Title.ToString() == "Question");
        Assert.Equal("m", Descendants(dialog).OfType<TextField>().Single().Text.ToString());
        TuiApplication.Top.ProcessKey(new KeyEvent(Key.Esc, new KeyModifiers()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(turn.IsCancellationRequested);
        _shell.Chat.SetModelCancellation(null);
        Pump();
    }

    [Fact]
    public async Task Application_adapter_journals_before_tool_execution_and_closes_a_cancelled_call_without_replay()
    {
        await using var app = new CliApplication();
        var services = (IServiceProvider)typeof(CliApplication).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var registry = services.GetRequiredService<IToolRegistry>();
        var entered = Signal();
        var tool = new WaitTool(entered);
        await registry.RegisterAsync(tool);
        var stateId = "adapter-recovery-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(stateId);
        await persistence.LoadStateAsync();
        var context = Context();
        foreach (var message in context.Messages) message.Id = Guid.NewGuid().ToString();
        var checkpoint = new CliTurnCheckpoint(persistence, () => persistence.CreateState(context));
        typeof(CliApplication).GetField("_turnCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, checkpoint);
        var provider = new Provider((_, _) => Task.FromResult(new AIResponse
        {
            Text = "Starting work", ToolCalls = [new ToolCallRequest { Id = "actual-call", Tool = tool.Id, Arguments = "{}" }]
        }));
        var running = _turns.RunAsync(_shell.Chat, context, default,
            _ => app.ProcessConversationTurnAsync(_shell.Chat, provider, registry, context), async () =>
            {
                checkpoint.Finish(context.Messages);
                Assert.True(await persistence.SaveStateAsync(persistence.CreateState(context)));
            });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var journal = ConfigDatabase.Instance.Query("SELECT ActiveToolCallId, Snapshot FROM CliConversationRecovery WHERE StateId = @id",
            new Microsoft.Data.Sqlite.SqliteParameter("@id", stateId)).Single();
        Assert.Equal("actual-call", journal["ActiveToolCallId"]);
        Assert.Contains("Starting work", (string)journal["Snapshot"]!);
        Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3)));
        var restored = Assert.IsType<ConversationState>(await new CliConversationPersistence(stateId).LoadStateAsync());
        Assert.Contains("Outcome unknown", restored.Messages.Single(message => message.Role == "tool").Content);
        Assert.Equal(1, provider.Calls);
        Assert.False(tool.FinishedNormally);
    }

    [Fact]
    public async Task Quit_during_compaction_stops_the_real_shell_loop_and_cancels_its_worker()
    {
        _shell.Dispose();
        TuiApplication.Top.RemoveAll();
        using var shell = new AppShell();
        var started = Signal();
        var cancelled = false;
        var sendQuit = Task.Run(async () =>
        {
            await started.Task;
            TuiApplication.MainLoop.Invoke(() => TuiApplication.Top.ProcessKey(
                new KeyEvent(Key.Q | Key.CtrlMask, new KeyModifiers { Ctrl = true })));
        });

        await shell.RunAsync(async token =>
        {
            shell.Chat.SetCompactionInProgress(true);
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                cancelled = token.IsCancellationRequested;
            }
        }).WaitAsync(TimeSpan.FromSeconds(3));

        await sendQuit.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(cancelled);
    }

    [Fact]
    public async Task Application_services_can_be_disposed_after_cancellation_without_starting_a_host()
    {
        var app = new CliApplication();
        app.RequestStop();

        await app.DisposeAsync();
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Closing_initial_provider_setup_resolves_the_wait_without_saving()
    {
        await using var app = new CliApplication();
        var waiting = app.OpenProviderSettingsAsync(_shell, _shell.Chat, isInitialSetup: true);
        _shell.Provider.OnNavigatedTo();
        var skip = Descendants(_shell.Provider.Root).OfType<Button>().Single(button => button.Text.ToString() == "Close");

        Click(skip);

        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    private ConversationTurnProcessorHooks Hooks(Provider provider) => new()
    {
        EnforceToolUseGrounding = false,
        OnTextDelta = _shell.Chat.AppendAssistantStream,
        GenerateResponseAsync = (_, _, delta, token) => CliApplication.RunModelRequestAsync(_shell.Chat,
            (callback, ct) => provider.GenerateResponseAsync([], new(), "test", cancellationToken: ct, textDeltaCallback: callback), delta, token)
    };

    private static ConversationTurnProcessor Processor(Provider provider, ITool? tool = null)
        => new(provider, new Registry(tool), new LlmConfig { Model = "test" }, new AppConfig());

    private void Stop()
    {
        Pump();
        Click(Descendants(_shell.Chat.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel"));
    }

    private static void Pump() { for (var i = 0; i < 8; i++) TuiApplication.MainLoop?.MainIteration(); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ToolContext Context() => new() { Messages = [new Message { Role = "system", Content = "Test context" }, new Message { Role = "user", Content = "Test request" }] };
    private static IEnumerable<View> Descendants(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Descendants(child)));
    private static void Click(Button button) => ((Action?)typeof(Button).GetField("Clicked", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(button))!.Invoke();

    private sealed class WaitTool(TaskCompletionSource entered) : ITool
    {
        public string Id => "wait";
        public string Description => "Wait for cancellation";
        public JsonSchema Parameters => new();
        public bool FinishedNormally { get; private set; }
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            FinishedNormally = true;
            return new ToolResult { Output = "finished" };
        }
    }

    private sealed class Provider(Func<int, CancellationToken, Task<AIResponse>> response) : IAIProvider
    {
        public int Calls;
        public string Id => "fake";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
            => response(Interlocked.Increment(ref Calls), cancellationToken);
    }

    private sealed class Registry(ITool? tool) : IToolRegistry
    {
        public Task RegisterAsync(ITool item) => Task.CompletedTask;
        public Task<bool> UnregisterAsync(string id) => Task.FromResult(false);
        public Task<ITool?> GetToolAsync(string id) => Task.FromResult(tool);
        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(tool == null ? new List<string>() : new List<string> { tool.Id });
        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) => Task.FromResult(new List<ToolDefinition>());
    }
}
