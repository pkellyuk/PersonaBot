using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkerReportRoutingTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    private readonly string _state = "cli-worker-parent-" + Guid.NewGuid().ToString("N");
    private readonly List<string> _reports = [];
    private readonly CliWorkerReports _queue = new(ConfigDatabase.Instance);
    public WorkerReportRoutingTests()
    {
        Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose()
    {
        foreach (var id in _reports) ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", id));
        ConfigDatabase.Instance.Execute("DELETE FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", _state));
        new ConversationPersistenceService(_state).DeleteStateAndArchives();
        _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static CliApplication App() => new(new AppConfig
    {
        DefaultProvider = "fixture", Llm = new() { Provider = "fixture", Model = "offline" },
        Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "offline" } }
    });
    private async Task<(CliConversationPersistence Persistence, ToolContext Context)> Bind(CliApplication app)
    {
        var persistence = new CliConversationPersistence(_state); await persistence.LoadStateAsync();
        var context = new ToolContext { ConversationStateId = _state, SessionId = Guid.NewGuid().ToString(), Directory = Environment.CurrentDirectory,
            Messages = [new() { Id = "system", Role = "system", Content = "Original instructions" }, new() { Id = "parent", Role = "user", Content = "Parent task" }] };
        Set(app, "_persistenceService", persistence); return (persistence, context);
    }
    private CliWorkerReport Report()
    {
        var id = Guid.NewGuid().ToString("N"); _reports.Add(id);
        return new(id, new(_state), "workers/" + id, "Offline checks", CliWorkerStatus.Succeeded, "All fixture checks passed",
            Environment.CurrentDirectory, "fixture", "offline");
    }

    [Fact]
    public async Task Active_parent_report_uses_the_existing_context_budget_processor_and_canonical_checkpoint()
    {
        await using var app = App(); var (persistence, context) = await Bind(app); var report = Report();
        await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        var provider = new Provider(); CliWorkerReportClaim? claim = null;
        await new CliTurnCoordinator().RunAsync(_shell.Chat, context, default, async token =>
        {
            using var lease = await persistence.BeginTurnAsync(token);
            claim = app.BeginWorkerReport(_shell.Chat, context, report);
            Assert.NotNull(claim); Assert.Equal(CliWorkerReportStatus.Processing, Assert.Single(_queue.ForOwner(report.Owner)).Status);
            var checkpoint = ConfigDatabase.Instance.ExecuteScalar<string>("SELECT Snapshot FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", _state));
            Assert.Contains("cli-worker-report-" + report.Id, checkpoint);
            await app.ProcessConversationTurnAsync(_shell.Chat, provider, new ToolRegistry(), context);
            Assert.True(await persistence.SaveStateAsync(persistence.CreateState(context)));
            app.FinishWorkerReport(claim, true);
        });
        Assert.Equal(1, provider.Calls); Assert.NotNull(provider.Budget); Assert.Null(_shell.Chat.ReplySuggestion);
        var saved = await new CliConversationPersistence(_state).LoadStateAsync();
        Assert.Equal("Original instructions", saved!.Messages[0].Content); Assert.Contains(saved.Messages, message => message.Content == "Parent understood the report");
        Assert.Single(saved.Messages, message => message.Id == "cli-worker-report-" + report.Id);
        Assert.Equal(CliWorkerReportStatus.Completed, Assert.Single(_queue.ForOwner(report.Owner)).Status);
        await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        Assert.Null(app.PeekWorkerReport(context)); Assert.Null(app.BeginWorkerReport(_shell.Chat, context, report)); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Another_selected_parent_keeps_the_report_queued_without_altering_its_messages()
    {
        await using var app = App(); var (_, context) = await Bind(app); var report = Report() with { Owner = new("different/parent", "different-project") };
        var original = context.Messages.ToArray(); await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        Assert.Null(app.PeekWorkerReport(context)); Assert.Throws<InvalidOperationException>(() => app.BeginWorkerReport(_shell.Chat, context, report));
        Assert.Equal(original, context.Messages); Assert.Equal(CliWorkerReportStatus.Queued, Assert.Single(_queue.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Same_state_in_a_different_project_cannot_receive_the_report()
    {
        await using var app = App(); var (_, context) = await Bind(app); var report = Report() with { Owner = new(_state, "other-project") };
        await app.QueueWorkerReportAsync(_shell.Chat, report, default); Assert.Null(app.PeekWorkerReport(context));
        Assert.Throws<InvalidOperationException>(() => app.BeginWorkerReport(_shell.Chat, context, report)); Assert.Equal(2, context.Messages.Count);
    }

    [Fact]
    public async Task Stale_parent_checkpoint_rolls_back_claim_and_leaves_loaded_messages_unchanged()
    {
        await using var app = App(); var (_, context) = await Bind(app); var report = Report();
        await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        var newer = new CliConversationPersistence(_state); await newer.LoadStateAsync();
        Assert.True(await newer.SaveStateAsync(new() { SessionId = "newer", Messages = [new() { Id = "new", Role = "user", Content = "Newer work" }] }));
        Assert.Throws<IOException>(() => app.BeginWorkerReport(_shell.Chat, context, report));
        Assert.Equal(2, context.Messages.Count); Assert.Equal(report.Id, app.PeekWorkerReport(context)!.Id);
        Assert.Equal(CliWorkerReportStatus.Queued, Assert.Single(_queue.ForOwner(report.Owner)).Status);
        Assert.Null(ConfigDatabase.Instance.ExecuteScalar<string>("SELECT Snapshot FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", _state)));
    }

    [Fact]
    public async Task Crash_after_claim_recovers_report_and_partial_work_without_starting_a_new_turn()
    {
        await using var app = App(); var (persistence, context) = await Bind(app); var report = Report();
        await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        using (await persistence.BeginTurnAsync(default)) Assert.NotNull(app.BeginWorkerReport(_shell.Chat, context, report));
        var restarted = new CliConversationPersistence(_state); var recovered = await restarted.LoadStateAsync();
        Assert.NotNull(restarted.RecoveryNotice); Assert.Single(recovered!.Messages, message => message.Id == "cli-worker-report-" + report.Id);
        Assert.Equal(1, ConfigDatabase.Instance.Execute("UPDATE CliWorkerReports SET Status=3,Notice='Fixture interrupted recovery' WHERE Id=@id AND Status=1", new SqliteParameter("@id", report.Id)));
        Assert.Null(app.PeekWorkerReport(context)); Assert.Equal(CliWorkerReportStatus.Interrupted, Assert.Single(_queue.ForOwner(report.Owner)).Status);
        var reopened = await new CliConversationPersistence(_state).LoadStateAsync();
        Assert.Single(reopened!.Messages, message => message.Id == "cli-worker-report-" + report.Id);
    }

    [Fact]
    public async Task Wait_loop_identifies_report_as_background_and_does_not_take_an_automation_iteration()
    {
        await using var app = App(); var (_, context) = await Bind(app); var report = Report();
        await app.QueueWorkerReportAsync(_shell.Chat, report, default);
        var method = typeof(CliApplication).GetMethod("WaitForNextTurnAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(app, [_shell.Chat, new NoAutomation(), context, CancellationToken.None])!;
        await task.WaitAsync(TimeSpan.FromSeconds(3)); var turn = task.GetType().GetProperty("Result")!.GetValue(task)!;
        Assert.False((bool)turn.GetType().GetProperty("IsAutomation")!.GetValue(turn)!);
        Assert.False((bool)turn.GetType().GetProperty("IsUserInput", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(turn)!);
        Assert.Equal(report.Id, ((CliWorkerReport)turn.GetType().GetProperty("WorkerReport")!.GetValue(turn)!).Id);
    }

    private sealed class Provider : IAIProvider
    {
        internal int Calls; internal IExecutionBudget? Budget;
        public string Id => "fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? onTokenReceived = null, RawStreamRecorder? streamRecorder = null)
        {
            Calls++; Budget = ExecutionBudgetScope.Current; Assert.Contains(messages, message => message.Content.Contains("[WORKER REPORT:"));
            return Task.FromResult(new AIResponse { Text = "Parent understood the report" });
        }
    }
    private sealed class NoAutomation : IAutomatonControlService
    {
        public Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default) => throw new Exception("Not automation");
        public Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default) => throw new Exception("Not automation");
        public AutomatonStatusSnapshot GetStatus() => new();
        public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now) => throw new Exception("Not automation");
        public AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now) => throw new Exception("Not automation");
        public void CompleteIteration(DateTimeOffset completedAt, string? error = null) => throw new Exception("Not automation");
    }
}
