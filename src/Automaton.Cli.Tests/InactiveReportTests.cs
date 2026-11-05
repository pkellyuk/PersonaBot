using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class InactiveReportTests
{
    [Fact]
    public async Task Inactive_parent_continues_automatically_with_current_model_without_touching_viewer()
    {
        await using var fixture = await Fixture.Create(); var original = fixture.Viewer.Messages.ToArray();
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync();
        await fixture.WaitFinished(report);
        Assert.Equal(1, fixture.Provider.Calls); Assert.Equal("parent-model", fixture.Provider.Model); Assert.NotNull(fixture.Provider.Budget);
        Assert.Equal(original, fixture.Viewer.Messages); Assert.Equal("viewer-model", fixture.Config.Llm.Model);
        var saved = await new CliConversationPersistence(fixture.State).LoadStateAsync();
        Assert.Contains(saved!.Messages, message => message.Id == "cli-worker-report-" + report.Id);
        Assert.Contains(saved.Messages, message => message.Content == "Parent continuation complete");
        Assert.Equal("parent-model", saved.SelectedModelId); Assert.Equal(fixture.Folder, saved.Directory);
        Assert.Equal(CliWorkerReportStatus.Completed, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
        fixture.Reports.Enqueue(report); await fixture.Pump.DispatchAsync(); Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Loaded_parent_is_left_for_the_foreground_report_path()
    {
        await using var fixture = await Fixture.Create(); var report = fixture.Enqueue();
        fixture.Activity.SetLoaded(fixture.State); await fixture.Pump.DispatchAsync();
        Assert.Empty(fixture.Pump.Active); Assert.Equal(0, fixture.Provider.Calls);
        Assert.Equal(CliWorkerReportStatus.Queued, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
        fixture.Activity.SetLoaded("other-parent"); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report); Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Opening_waits_for_report_save_then_loads_the_latest_parent_state()
    {
        await using var fixture = await Fixture.Create(); fixture.Provider.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var opening = fixture.App.SwitchToSavedChatAsync(fixture.Shell.Chat, fixture.Viewer, fixture.State);
        Assert.False(opening.IsCompleted); Assert.Equal("Unrelated viewer", fixture.Viewer.Messages.Single().Content);
        fixture.Provider.Gate.SetResult(); await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(fixture.Viewer.Messages, message => message.Content == "Parent continuation complete");
        Assert.Equal(fixture.State, fixture.Viewer.ConversationStateId); Assert.Empty(fixture.Pump.Active);
        fixture.Enqueue(); await fixture.Pump.DispatchAsync(); Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Menu_stop_cancels_only_the_report_turn_and_preserves_partial_parent_work()
    {
        await using var fixture = await Fixture.Create(); fixture.Provider.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously); fixture.Provider.Partial = "Partial background answer";
        using var foreground = new CancellationTokenSource(); fixture.Shell.Chat.SetModelCancellation(foreground);
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        UiActionTestDriver.ChooseShell("Stop report: Parent chat [" + report.Id[..8] + "]"); Pump();
        await fixture.WaitFinished(report); Assert.False(foreground.IsCancellationRequested);
        Assert.Equal(CliWorkerReportStatus.Interrupted, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
        var saved = await new CliConversationPersistence(fixture.State).LoadStateAsync(); Assert.Contains(saved!.Messages, message => message.Content.Contains("Partial background answer"));
        await fixture.Pump.DispatchAsync(); Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Cancelling_opening_keeps_report_running_and_preserves_viewer()
    {
        await using var fixture = await Fixture.Create(); fixture.Provider.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var opening = fixture.App.SwitchToSavedChatAsync(fixture.Shell.Chat, fixture.Viewer, fixture.State);
        Assert.False(opening.IsCompleted); UiActionTestDriver.ChooseShell("Cancel opening chat"); Pump();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(fixture.Pump.Active); Assert.Equal("Unrelated viewer", fixture.Viewer.Messages.Single().Content);
        fixture.Provider.Gate.SetResult(); await fixture.WaitFinished(report);
    }

    [Theory]
    [InlineData("Allow")]
    [InlineData("Deny")]
    [InlineData("Stop report turn")]
    public async Task Report_permission_uses_parent_policy_and_owns_its_stop_button(string answer)
    {
        await using var fixture = await Fixture.Create(); fixture.Provider.Permission = true;
        using var foreground = new CancellationTokenSource(); fixture.Shell.Chat.SetModelCancellation(foreground); fixture.Shell.Chat.RestoreLocalPermissionMode(true);
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync();
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Report Permission"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Report Permission");
        var stop = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == answer); stop.SetFocus(); stop.ProcessKey(new(Key.Enter, new())); Pump();
        await fixture.WaitFinished(report); Assert.False(foreground.IsCancellationRequested); Assert.Equal(answer == "Allow" ? 1 : 0, fixture.Tool.Effects);
        Assert.Equal("Unrelated viewer", fixture.Viewer.Messages.Single().Content);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("project")]
    [InlineData("folder")]
    public async Task Invalid_parent_is_deferred_without_model_or_other_chat_writes(string invalid)
    {
        await using var fixture = await Fixture.Create(); var report = fixture.Enqueue(invalid == "missing" ? new("not-a-saved-parent") : invalid == "project" ? new(fixture.State, "wrong-project") : null);
        if (invalid == "folder")
        {
            var writer = new CliConversationPersistence(fixture.State); var state = (await writer.LoadStateAsync())!; state.Directory = Path.Combine(fixture.Folder, "missing"); Assert.True(await writer.SaveStateAsync(state));
        }
        await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report); Assert.Equal(0, fixture.Provider.Calls);
        Assert.Equal(CliWorkerReportStatus.Deferred, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
        Assert.Equal("Unrelated viewer", fixture.Viewer.Messages.Single().Content);
    }

    [Fact]
    public async Task Ordinal_unicode_identity_retains_the_database_spelling_and_project_foreign_key()
    {
        await using var fixture = await Fixture.Create(unicode: true, project: true);
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report);
        Assert.Equal(1, fixture.Provider.Calls); var saved = await new CliConversationPersistence(fixture.State).LoadStateAsync();
        Assert.Equal(fixture.Project, saved!.ProjectId); Assert.Contains(saved.Messages, message => message.Content == "Parent continuation complete");
        Assert.Equal(CliWorkerReportStatus.Completed, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Opening_reservation_prevents_another_background_turn_from_overtaking_it()
    {
        var activity = new CliConversationActivity(); activity.SetLoaded("visible"); Assert.Null(activity.TryBeginBackground("VISIBLE"));
        var background = activity.TryBeginBackground("parent")!; using var stop = new CancellationTokenSource();
        var opening = activity.BeginOpeningAsync("PARENT", stop.Token); Assert.False(opening.IsCompleted); Assert.Null(activity.TryBeginBackground("parent"));
        background.Dispose(); using var reservation = await opening; Assert.Null(activity.TryBeginBackground("parent"));
        activity.SetLoaded("parent"); reservation.Dispose(); Assert.Null(activity.TryBeginBackground("parent"));
        using var old = activity.TryBeginBackground("visible"); Assert.NotNull(old);
    }

    [Fact]
    public async Task Cancelled_opening_releases_its_reservation_without_cancelling_background_owner()
    {
        var activity = new CliConversationActivity(); using var background = activity.TryBeginBackground("parent")!;
        using var stop = new CancellationTokenSource(); var opening = activity.BeginOpeningAsync("parent", stop.Token); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening); Assert.Null(activity.TryBeginBackground("parent"));
        background.Dispose(); using var next = activity.TryBeginBackground("parent"); Assert.NotNull(next);
    }

    [Fact]
    public async Task Activity_ownership_is_held_through_managed_operation_drain_and_final_save()
    {
        await using var fixture = await Fixture.Create(); fixture.Provider.HoldOperation = true;
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Until(() => fixture.Provider.Held != null); var opening = fixture.Activity.BeginOpeningAsync(fixture.State, default);
        Until(() => fixture.Provider.Budget!.Token.IsCancellationRequested);
        Assert.False(opening.IsCompleted); Assert.Single(fixture.Pump.Active);
        fixture.Provider.Held!.Dispose(); await fixture.WaitFinished(report); using var reservation = await opening;
        Assert.Equal(CliWorkerReportStatus.Interrupted, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
        var saved = await new CliConversationPersistence(fixture.State).LoadStateAsync(); Assert.Contains(saved!.Messages, message => message.Id == "cli-worker-report-" + report.Id);
    }

    [Fact]
    public async Task Recovered_parent_is_deferred_for_review_before_new_automatic_model_work()
    {
        await using var fixture = await Fixture.Create(); var writer = new CliConversationPersistence(fixture.State); var state = (await writer.LoadStateAsync())!;
        writer.Checkpoint(state); var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report);
        Assert.Equal(0, fixture.Provider.Calls); Assert.Equal(CliWorkerReportStatus.Deferred, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Archived_parent_does_not_start_an_automatic_report_turn()
    {
        await using var fixture = await Fixture.Create();
        ConfigDatabase.Instance.Execute("UPDATE ConversationState SET IsArchived=1 WHERE Id=@id", new SqliteParameter("@id", fixture.State));
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report);
        Assert.Equal(0, fixture.Provider.Calls); Assert.Equal(CliWorkerReportStatus.Deferred, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Project_location_is_resolved_like_foreground_activation_instead_of_using_another_projects_saved_folder()
    {
        await using var fixture = await Fixture.Create(project: true);
        var writer = new CliConversationPersistence(fixture.State, fixture.Project); var state = (await writer.LoadStateAsync())!;
        state.Directory = CliTestEnvironment.HomeDirectory; state.Worktree = CliTestEnvironment.HomeDirectory; Assert.True(await writer.SaveStateAsync(state));
        var report = fixture.Enqueue(); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report);
        var saved = (await writer.LoadStateAsync())!;
        Assert.Equal(1, fixture.Provider.Calls); Assert.Equal(fixture.Folder, saved.Directory); Assert.Equal(fixture.Folder, saved.Worktree);
        Assert.Equal(CliWorkerReportStatus.Completed, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Stopped_worker_report_cannot_launch_replacement_workers_without_a_human_request()
    {
        await using var fixture = await Fixture.Create();
        fixture.App.ConfigureWorkers(fixture.Shell.Chat, fixture.Viewer, fixture.Tools, new Factory(fixture.Provider));
        await fixture.Tools.RegisterAsync(Field<ServiceProvider>(fixture.App, "_serviceProvider").GetServices<ITool>().Single(tool => tool.Id == "background_worker"));
        fixture.Provider.StartWorker = true;
        var report = fixture.Enqueue(status: CliWorkerStatus.Stopped); await fixture.Pump.DispatchAsync(); await fixture.WaitFinished(report);
        Assert.Equal(2, fixture.Provider.Calls); Assert.True(fixture.Provider.OfferedWorker);
        Assert.Empty(Field<CliWorkers>(fixture.App, "_workers").ForOwner(report.Owner));
        var saved = (await new CliConversationPersistence(fixture.State).LoadStateAsync())!;
        Assert.Contains(saved.Messages, message => message.Role == "tool" && message.Content.Contains("stopped-worker report cannot start replacement workers"));
        Assert.Equal(CliWorkerReportStatus.Completed, Assert.Single(fixture.Reports.ForOwner(report.Owner)).Status);
    }

    [Fact]
    public async Task Narrow_report_permission_keeps_complete_details_scrollable_and_stop_visible()
    {
        await using var fixture = await Fixture.Create();
        ((FakeDriver)Tui.Driver).SetBufferSize(50, 20); Tui.Top.Frame = new(0, 0, 50, 20);
        var detail = string.Join("\n", Enumerable.Range(0, 30).Select(index => "Requested operation " + index + ": inspect the parent's working folder."));
        var permission = fixture.Shell.Chat.RequestReportPermissionAsync(detail, "Parent chat", false, () => { }, default);
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Report Permission"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Report Permission"); Pump();
        var text = Assert.Single(Find(dialog).OfType<TextView>());
        Assert.True(text.ReadOnly); Assert.True(text.WordWrap); Assert.True(text.CanFocus);
        Assert.Contains(detail, text.Text.ToString()!.Replace("\r\n", "\n"));
        text.SetFocus(); text.ProcessKey(new(Key.CtrlMask | Key.End, new()));
        var stop = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop report turn");
        Assert.InRange(stop.Frame.Bottom, 1, dialog.Bounds.Height);
        var deny = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Deny"); deny.SetFocus(); deny.ProcessKey(new(Key.Enter, new())); Pump();
        Assert.False(await permission);
    }

    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
        internal string State = "inactive-parent-" + Guid.NewGuid().ToString("N"); internal string? Project;
        internal readonly string Folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "inactive-parent", Guid.NewGuid().ToString("N"))).FullName;
        internal readonly AppShell Shell = new(); internal CliApplication App = null!; internal ToolContext Viewer = null!;
        internal readonly Provider Provider = new(); internal readonly PermissionProbe Tool = new(); internal readonly CliToolRegistry Tools = new();
        internal readonly AppConfig Config = new() { DefaultProvider = "parent", Llm = new() { Provider = "parent", Model = "viewer-model", ContextLimitTokens = 32768 },
            Providers = new() { ["parent"] = new() { Type = "mock", DefaultModel = "parent-model", IsCloud = true, MaxOutputTokens = 128 } } };
        internal CliWorkerReports Reports => Field<CliWorkerReports>(App, "_workerReports");
        internal CliInactiveReportPump Pump => Field<CliInactiveReportPump>(App, "_inactiveReports");
        internal CliConversationActivity Activity => Field<CliConversationActivity>(App, "_conversationActivity");
        private readonly List<CliWorkerReport> _reports = [];
        internal static async Task<Fixture> Create(bool unicode = false, bool project = false)
        {
            var fixture = new Fixture(); if (unicode) fixture.State = "inactive-é-σ-" + Guid.NewGuid().ToString("N");
            Tui.Init(new FakeDriver()); fixture.Shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(fixture._previous);
            if (project) { fixture.Project = Guid.NewGuid().ToString(); ConfigDatabase.Instance.SaveProject(fixture.Project, "Parent project", fixture.Folder); }
            fixture.App = new(fixture.Config); fixture.Viewer = new() { ConversationStateId = "viewer-state", SessionId = "viewer-session", Directory = fixture.Folder,
                Messages = [new() { Role = "user", Content = "Unrelated viewer" }] };
            fixture.Shell.Chat.ConfigurePermissionPolicy(() => "ask");
            await fixture.Tools.RegisterAsync(fixture.Tool);
            var store = new CliConversationPersistence(fixture.State, fixture.Project); await store.LoadStateAsync();
            Assert.True(await store.SaveStateAsync(new() { SessionId = fixture.State, DisplayName = "Parent chat", ProjectId = fixture.Project, Directory = fixture.Folder, Worktree = fixture.Folder,
                SelectedProviderKey = "parent", SelectedModelId = "parent-model", FullPermissionMode = false,
                Messages = [new() { Id = "system", Role = "system", Content = "Parent instructions" }, new() { Id = "task", Role = "user", Content = "Explain a concept" }] }));
            fixture.App.ConfigureInactiveReports(fixture.Shell, fixture.Viewer, fixture.Tools, new Factory(fixture.Provider), () => fixture.Config, automatic: false);
            return fixture;
        }
        internal CliWorkerReport Enqueue(CliWorkerOwner? owner = null, CliWorkerStatus status = CliWorkerStatus.Succeeded)
        {
            var id = Guid.NewGuid().ToString("N"); var report = new CliWorkerReport(id, owner ?? new(State, Project), "workers/" + id, "Explain concept", status,
                "The worker's concept report", Folder, "old-worker-provider", "old-worker-model");
            Reports.Enqueue(report); _reports.Add(report); return report;
        }
        internal async Task WaitFinished(CliWorkerReport report)
        {
            for (var i = 0; i < 1000 && (Pump.Active.Any(item => item.Id == report.Id) || Reports.ForOwner(report.Owner).Single(item => item.Id == report.Id).Status == CliWorkerReportStatus.Queued); i++) { PumpUi(); await Task.Delay(5); }
            Assert.DoesNotContain(Pump.Active, item => item.Id == report.Id);
        }
        private static void PumpUi() => InactiveReportTests.Pump();
        public async ValueTask DisposeAsync()
        {
            Provider.Gate?.TrySetResult(); Provider.Held?.Dispose(); await App.DisposeAsync(); Shell.Dispose();
            foreach (var report in _reports) ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", report.Id));
            new ConversationPersistenceService(State, Project).DeleteStateAndArchives();
            if (Project != null) ConfigDatabase.Instance.DeleteProject(Project); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous);
        }
    }
    private sealed class Factory(Provider provider) : IProviderFactory
    { public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider; }
    private sealed class Provider : IAIProvider
    {
        internal int Calls; internal string? Model; internal CliExecutionBudget? Budget; internal bool Permission; internal string? Partial;
        internal TaskCompletionSource? Gate; internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HoldOperation; internal IModelExecution? Held; internal bool StartWorker; internal bool OfferedWorker;
        public string Id => "fixture";
        public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null, int? maxTokens = null,
            CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Calls++; Model = model; Budget = (CliExecutionBudget?)ExecutionBudgetScope.Current; textDeltaCallback?.Invoke(Partial ?? ""); Entered.TrySetResult();
            if (HoldOperation) Held = Budget!.BeginModel([], [], 1, cancellationToken);
            if (Gate != null) await Gate.Task.WaitAsync(cancellationToken);
            OfferedWorker |= tools.ContainsKey("background_worker");
            if (StartWorker && Calls == 1) return new() { ToolCalls = [new() { Id = "replacement", Tool = "background_worker", Arguments = "{\"action\":\"start\",\"title\":\"Replacement\",\"brief\":\"Restart stopped work\"}" }] };
            return Permission && Calls == 1 ? new() { ToolCalls = [new() { Id = "permission", Tool = "inactive_permission_probe", Arguments = "{}" }] } : new() { Text = "Parent continuation complete" };
        }
    }
    private sealed class PermissionProbe : ITool
    {
        internal int Effects; public string Id => "inactive_permission_probe"; public string Description => "Fixture permission"; public JsonSchema Parameters => new();
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        { await context.AskPermissionCallback!(new() { Permission = "Fixture operation" }); Effects++; return new() { Output = "Fixture completed" }; }
    }
}
