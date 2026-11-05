using System.Reflection;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class HostedWorkTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Closing_admission_cancels_and_waits_for_all_accepted_cleanup_and_concurrent_disposers()
    {
        var host = new CliHostedWork(default); var entered = Signal(); var cancelled = Signal(); var release = Signal(); var left = false;
        Assert.True(host.TryRun("held cleanup", async token =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); await release.Task; left = true; }
        }));
        await entered.Task;
        var first = host.DisposeAsync().AsTask(); var second = host.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Same(first, second); Assert.False(first.IsCompleted);
            Assert.False(host.TryRun("late", _ => throw new Exception("Late work ran")));
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(left);
    }

    [Fact]
    public async Task Synchronous_callback_failures_are_observed_after_other_cleanup_finishes()
    {
        var host = new CliHostedWork(default); var release = Signal();
        Assert.True(host.TryRun("fault fixture", _ => throw new IOException("fixture failure")));
        Assert.True(host.TryRun("cleanup fixture", _ => release.Task));
        var drain = host.DisposeAsync().AsTask(); Assert.False(drain.IsCompleted); release.SetResult();
        var error = await Assert.ThrowsAsync<AggregateException>(() => drain);
        Assert.Contains("fault fixture", Assert.Single(error.InnerExceptions).Message);
        Assert.False(host.TryRun("after failure", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Admission_races_never_leave_an_accepted_delegate_outside_the_drain()
    {
        var host = new CliHostedWork(default); var start = Signal(); var entered = 0; var exited = 0;
        Assert.True(host.TryRun("first callback", async token =>
        {
            Interlocked.Increment(ref entered);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Increment(ref exited); }
        }));
        var candidates = Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return host.TryRun("racing callback", async token =>
            {
                Interlocked.Increment(ref entered);
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref exited); }
            });
        })).ToArray();
        var close = Task.Run(async () => { await start.Task; await host.DisposeAsync(); });
        start.SetResult(); var accepted = await Task.WhenAll(candidates); await close;
        Assert.Equal(1 + accepted.Count(value => value), entered); Assert.Equal(entered, exited);
        Assert.False(host.TryRun("late", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Direct_registered_tools_are_owned_until_their_final_cleanup_returns()
    {
        var host = new CliHostedWork(default); var entered = Signal(); var cancelled = Signal(); var release = Signal();
        var registry = new CliToolRegistry(default, host);
        await registry.RegisterAsync(new Tool(async context =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
            finally { cancelled.SetResult(); await release.Task; }
            return new();
        }));
        var tool = (await registry.GetToolAsync("held"))!; var running = tool.ExecuteAsync("{}", new()); await entered.Task;
        var drain = host.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running); await drain.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.ExecuteAsync("{}", new()));
    }

    [Fact]
    public async Task Hosted_roots_preserve_budget_failure_type_and_reason_instead_of_replacing_it_with_generic_cancellation()
    {
        await using var host = new CliHostedWork(default); var registry = new CliToolRegistry(default, host);
        await registry.RegisterAsync(new Tool(context =>
        {
            var budget = ExecutionBudgetScope.Current!;
            for (var i = 0; i < 81; i++)
            {
                using var model = budget.BeginModel([], [], 1, context.CancellationToken);
                budget.BeforeModelRequest(); model.Complete(new() { Text = "ok" });
            }
            return Task.FromResult(new ToolResult());
        }));
        var tool = (await registry.GetToolAsync("held"))!;
        var failure = await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => tool.ExecuteAsync("{}", new()));
        Assert.Contains("Model request budget exhausted", failure.Message);
    }

    [Fact]
    public async Task Hosted_calls_keep_the_task_cancellation_contract_for_their_own_caller_token()
    {
        await using var host = new CliHostedWork(default); using var caller = new CancellationTokenSource(); var entered = Signal();
        var running = host.RunAsync("caller cancellation", async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return 1; }, caller.Token);
        await entered.Task; caller.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(running.IsCanceled);
    }

    [Fact]
    public async Task Incoming_streaming_turns_receive_host_cancellation_and_finish_before_drain()
    {
        var host = new CliHostedWork(default); var entered = Signal(); var cancelled = Signal(); var release = Signal();
        var runner = new Runner(async token =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); await release.Task; }
        });
        var state = await NewState(); var identity = new DeviceIdentityService();
        using var owner = new RemoteSessionService(identity, new Commands(), runner, null, null, host);
        owner.HandleInboundEnvelope(Input(identity, state)); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var drain = host.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(owner.IsGenerationActive(state));
        owner.HandleInboundEnvelope(Input(identity, state)); Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Incoming_request_remains_owned_after_the_runner_returns_until_its_terminal_reply_finishes()
    {
        var host = new CliHostedWork(default); var state = await NewState(); var identity = new DeviceIdentityService();
        var runner = new Runner(async _ => await Task.Yield());
        using var owner = new RemoteSessionService(identity, new Commands(), runner, null, null, host);
        using var release = new ManualResetEventSlim(); var terminal = Signal(); var input = Input(identity, state);
        owner.OutboundMessageCreated += (_, json) =>
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json)!;
            if (envelope.ReplyTo != input.Id || envelope.Type != ConnectionMessageTypes.SessionEvent) return;
            var body = ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(envelope)!;
            if (body.Kind != "status" || body.Stream != "session") return;
            terminal.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5)), "Terminal reply was never released");
        };
        owner.HandleInboundEnvelope(input); await terminal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var drain = host.DisposeAsync().AsTask();
        try { Assert.False(drain.IsCompleted); Assert.Equal(1, runner.Calls); }
        finally { release.Set(); }
        await drain.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Remote_tool_invocations_keep_the_owner_token_through_registered_tool_cleanup()
    {
        var host = new CliHostedWork(default); var entered = Signal(); var cancelled = Signal(); var release = Signal();
        var registry = new CliToolRegistry(default, host);
        await registry.RegisterAsync(new RemoteTool(async context =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
            finally { cancelled.SetResult(); await release.Task; }
            return new();
        }));
        var identity = new DeviceIdentityService();
        using var owner = new RemoteSessionService(identity, new Commands(), null, null, null, host);
        owner.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ToolInvoke, "tool-fixture-peer",
            new ToolInvokeBody { ToolId = "remote-held", ArgsJson = "{}" }, identity.LoadOrCreate().DeviceId));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); var drain = host.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scheduled_runs_drain_through_final_bookkeeping_and_claim_release(bool stopHost)
    {
        var host = new CliHostedWork(default); var entered = Signal(); var cancelled = Signal(); var release = Signal();
        var runner = new Runner(async token =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); await release.Task; }
        });
        var calendar = new CalendarService(); var task = await NewScheduledTask(calendar);
        var scheduler = new CalendarSchedulerService(calendar, runner, new InboxService(), host);
        Assert.True(await scheduler.RunNowAsync(task.Id)); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Task drain;
        if (stopHost) drain = host.DisposeAsync().AsTask();
        else
        {
            scheduler.Stop();
            try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { release.TrySetResult(); await host.DisposeAsync(); throw; }
            drain = host.DisposeAsync().AsTask();
        }
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted);
            Assert.True((await calendar.GetTaskAsync(task.Id))!.IsClaimed);
        }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(scheduler.IsTaskRunning(task.Id)); Assert.False((await calendar.GetTaskAsync(task.Id))!.IsClaimed);
        Assert.Equal("Stopped", Assert.Single(await calendar.ListRunsAsync(task.Id)).Outcome);
        Assert.False(await scheduler.RunNowAsync(task.Id));
    }

    [Fact]
    public async Task Refusing_a_scheduled_child_releases_the_claim_acquired_by_its_accepted_starter()
    {
        var calendar = new CalendarService(); var task = await NewScheduledTask(calendar); var runner = new Runner(_ => Task.CompletedTask);
        var scheduler = new CalendarSchedulerService(calendar, runner, null, new RefuseScheduledChild());
        Assert.False(await scheduler.RunNowAsync(task.Id)); Assert.Equal(0, runner.Calls);
        Assert.False(scheduler.IsTaskRunning(task.Id)); Assert.False((await calendar.GetTaskAsync(task.Id))!.IsClaimed);
        Assert.Empty(await calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task Application_disposal_closes_inbound_work_and_all_callers_await_the_same_cleanup()
    {
        var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var host = services.GetRequiredService<IHostedWork>();
        Assert.Same(host, typeof(RemoteSessionService).GetField("_workHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(services.GetRequiredService<RemoteSessionService>()));
        Assert.Same(host, typeof(SlaveConnectionService).GetField("_workHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(services.GetRequiredService<SlaveConnectionService>()));
        Assert.Same(host, typeof(CalendarSchedulerService).GetField("_workHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(services.GetRequiredService<CalendarSchedulerService>()));
        Assert.Same(host, typeof(CliMasterServerService).GetField("_workHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(services.GetRequiredService<CliMasterServerService>()));
        var cancelled = Signal(); var release = Signal();
        Assert.True(host.TryRun("application cleanup fixture", async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); await release.Task; }
        }));
        var first = app.DisposeAsync().AsTask(); var second = app.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Same(first, second); Assert.False(first.IsCompleted); }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(host.TryRun("late application work", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Scheduler_polling_loop_is_owned_and_cannot_restart_after_admission_closes()
    {
        await using var host = new CliHostedWork(default);
        var database = new ConfigDatabase(Path.Combine(CliTestEnvironment.HomeDirectory, "empty-scheduler-" + Guid.NewGuid().ToString("N") + ".db"));
        var runner = new Runner(_ => throw new Exception("Empty scheduler unexpectedly ran a turn"));
        var scheduler = new CalendarSchedulerService(new CalendarService(database), runner, null, host);
        scheduler.Start(); Assert.True(scheduler.IsRunning);
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(scheduler.IsRunning);
        scheduler.Start(); Assert.False(scheduler.IsRunning); Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task A_failing_shutdown_callback_does_not_skip_the_remaining_application_cleanup()
    {
        var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var shutdown = (CancellationTokenSource)typeof(Automaton.Cli.Services.Application).GetField("_shutdown", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var host = services.GetRequiredService<IHostedWork>(); var cancelled = Signal(); var release = Signal(); var left = false;
        using var failure = shutdown.Token.Register(() => throw new IOException("shutdown callback fixture"));
        Assert.True(host.TryRun("cleanup after bad callback", async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.SetResult(); await release.Task; left = true; }
        }));
        var drain = app.DisposeAsync().AsTask();
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<AggregateException>(() => drain);
        Assert.Contains("shutdown callback fixture", error.ToString()); Assert.True(left);
        Assert.False(host.TryRun("late after failed shutdown", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Slave_stop_waits_for_receive_loop_cleanup_even_when_a_cancellation_callback_throws()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var slave = services.GetRequiredService<SlaveConnectionService>();
        using var connection = new CancellationTokenSource(); using var failure = connection.Token.Register(() => throw new IOException("connection callback fixture"));
        var entered = Signal(); var cancelled = Signal(); var release = Signal(); var left = false;
        var loop = Task.Run(async () =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, connection.Token); }
            finally { cancelled.SetResult(); await release.Task; left = true; }
        });
        typeof(SlaveConnectionService).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(slave, connection);
        typeof(SlaveConnectionService).GetField("_backgroundTask", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(slave, loop);
        await entered.Task; var stop = slave.StopAsync(new CancellationToken(true));
        try { await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(stop.IsCompleted); }
        finally { release.TrySetResult(); }
        await stop.WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(left);
    }

    private static async Task<string> NewState()
    {
        var state = "host-lifetime-" + Guid.NewGuid().ToString("N");
        Assert.True(await new ConversationPersistenceService(state).SaveStateAsync(new() { SessionId = Guid.NewGuid().ToString(), Directory = CliTestEnvironment.HomeDirectory, Worktree = CliTestEnvironment.HomeDirectory }));
        return state;
    }
    private static async Task<CalendarTask> NewScheduledTask(CalendarService calendar)
    {
        var state = await NewState();
        return await calendar.CreateTaskAsync(new() { Title = "Hosted lifetime fixture", DueDate = DateTime.UtcNow.AddDays(30).Date, NextRunAt = DateTime.UtcNow.AddDays(30), SourceSessionId = state, Schedule = new() { TargetSessionId = state, TimeZoneId = "UTC" } });
    }
    private static ConnectionEnvelope Input(DeviceIdentityService identity, string state) => ConnectionMessageSerializer.CreateEnvelope(
        ConnectionMessageTypes.SessionInput, "host-fixture-peer", new SessionInputBody { Kind = SessionInputBody.KindConversationSendStreaming, StateId = state, UserMessage = "Host lifetime", FallbackWorkingDirectory = CliTestEnvironment.HomeDirectory }, identity.LoadOrCreate().DeviceId);
    private sealed class RefuseScheduledChild : IHostedWork
    {
        public bool TryRun(string name, Func<CancellationToken, Task> operation)
        { if (name == "calendar scheduled run") return false; _ = operation(default); return true; }
    }
    private sealed class Tool(Func<ToolContext, Task<ToolResult>> run) : ITool
    {
        public string Id => "held"; public string Description => "Hosted tool fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" };
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => run(context);
    }
    private sealed class RemoteTool(Func<ToolContext, Task<ToolResult>> run) : ITool, IRemoteInvokable
    {
        public string Id => "remote-held"; public string Description => "Remote hosted tool fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" };
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => run(context);
    }
    private sealed class Commands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected command");
    }
    private sealed class Runner(Func<CancellationToken, Task> run) : IRemoteConversationService
    {
        internal int Calls;
        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) => Execute(stateId, cancellationToken);
        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) => Execute(stateId, cancellationToken);
        private async Task<RemoteConversationTranscript> Execute(string state, CancellationToken token)
        { Calls++; await run(token); return new() { StateId = state, Messages = [new() { Role = "assistant", Content = "Done" }] }; }
        public void ClearConversation(string stateId) { }
    }
}
