using System.Reflection;
using Automaton.Cli.Shell;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkerPermissionTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private string _policy = PermissionOverride.None;
    private bool _readFails;

    public WorkerPermissionTests()
    {
        Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi();
        _shell.Chat.ConfigurePermissionPolicy(() => _readFails ? throw new IOException("Unavailable policy") : _policy);
        Pump(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Click(Dialog dialog, string text)
    {
        var button = Find(dialog).OfType<Button>().Single(item => item.Text.ToString() == text);
        button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump();
    }
    private Dialog WorkerDialog
    {
        get { Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Worker Permission"));
            return Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Worker Permission"); }
    }
    private int HistoryCount => ((System.Collections.ICollection)_shell.Chat.GetType().GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Chat)!).Count;

    [Theory]
    [InlineData("none", false, true, false)]
    [InlineData("none", true, false, true)]
    [InlineData("ask", true, true, false)]
    [InlineData("all", false, false, true)]
    [InlineData("all", true, false, true)]
    public async Task Worker_uses_its_captured_flag_and_live_policy_independently_of_viewer(string policy, bool workerFull, bool viewerFull, bool auto)
    {
        _policy = policy; _shell.Chat.RestoreLocalPermissionMode(viewerFull); _shell.Chat.SetPeerPermissionOwner(true);
        var before = HistoryCount;
        var permission = _shell.Chat.RequestWorkerPermissionAsync("Run the checks?", "Tests", "Project / parent-a", workerFull, () => throw new Exception("Not stopping"), default);
        if (auto) { Until(() => permission.IsCompleted); Assert.True(await permission); Assert.False(_shell.Chat.HasModalUi); }
        else
        {
            var dialog = WorkerDialog;
            Assert.DoesNotContain(Find(dialog).OfType<Button>(), button => button.Text.ToString() == "Full Permission");
            var text = Assert.Single(Find(dialog).OfType<Label>()).Text.ToString()!;
            Assert.Contains("Worker: Tests", text); Assert.Contains("Parent chat: Project / parent-a", text); Assert.Contains("Run the checks?", text);
            Click(dialog, "Deny"); Assert.False(await permission.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        Assert.Equal(before, HistoryCount); Assert.Equal(viewerFull, _shell.Chat.FullPermissionMode);
        Assert.Equal("Perm: PEER", _shell.Chat.PermissionModeLabel);
    }

    [Fact]
    public async Task Failed_policy_read_does_not_reuse_previous_all_or_captured_full()
    {
        _policy = "all"; _shell.Chat.RefreshPermissionPolicy(); _readFails = true;
        var permission = _shell.Chat.RequestWorkerPermissionAsync("Write?", "Worker", "Parent", true, () => { }, default);
        Click(WorkerDialog, "Deny"); Assert.False(await permission.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Stop_worker_targets_only_the_captured_worker_and_does_not_mutate_viewer()
    {
        using var worker = new CancellationTokenSource(); using var foreground = new CancellationTokenSource();
        using var nextForeground = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(foreground); var before = HistoryCount;
        var permission = _shell.Chat.RequestWorkerPermissionAsync("Run?", "Worker A", "Parent A", false, worker.Cancel, worker.Token);
        var dialog = WorkerDialog; _shell.Chat.SetModelCancellation(nextForeground);
        Click(dialog, "Stop worker");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(worker.IsCancellationRequested); Assert.False(foreground.IsCancellationRequested); Assert.False(nextForeground.IsCancellationRequested);
        Until(() => !_shell.Chat.HasModalUi); Assert.Equal(before, HistoryCount);
    }

    [Fact]
    public async Task Queued_worker_cancellation_never_creates_a_dialog_or_cancels_foreground()
    {
        using var worker = new CancellationTokenSource(); using var foreground = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(foreground);
        var primary = _shell.Chat.RequestPermissionAsync("Foreground?"); Until(() => _shell.Chat.HasModalUi);
        var queued = _shell.Chat.RequestWorkerPermissionAsync("Worker?", "Queued", "Parent", false, worker.Cancel, worker.Token);
        worker.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Permission Request");
        Assert.DoesNotContain(Tui.Top.Subviews.OfType<Dialog>(), item => item.Title.ToString() == "Worker Permission");
        Click(dialog, "Allow"); Assert.True(await primary.WaitAsync(TimeSpan.FromSeconds(3))); Assert.False(foreground.IsCancellationRequested);
    }

    [Fact]
    public async Task Queued_foreground_prompt_keeps_request_time_cancellation_owner()
    {
        using var first = new CancellationTokenSource(); using var original = new CancellationTokenSource(); using var replacement = new CancellationTokenSource();
        var worker = _shell.Chat.RequestWorkerPermissionAsync("Worker?", "First", "Parent", false, first.Cancel, first.Token);
        var dialog = WorkerDialog; _shell.Chat.SetModelCancellation(original);
        var foreground = _shell.Chat.RequestPermissionAsync("Foreground queued?"); _shell.Chat.SetModelCancellation(replacement);
        Click(dialog, "Allow"); Assert.True(await worker.WaitAsync(TimeSpan.FromSeconds(3)));
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(item => item.Title.ToString() == "Permission Request"));
        Click(Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Permission Request"), "Stop turn");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => foreground.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(original.IsCancellationRequested); Assert.False(first.IsCancellationRequested); Assert.False(replacement.IsCancellationRequested);
    }

    [Fact]
    public async Task Worker_allow_does_not_grant_full_or_append_to_viewed_history()
    {
        var before = HistoryCount;
        var permission = _shell.Chat.RequestWorkerPermissionAsync("Read?", "Worker", "Parent", false, () => { }, default);
        Click(WorkerDialog, "Allow"); Assert.True(await permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(_shell.Chat.FullPermissionMode); Assert.Equal(before, HistoryCount);
    }

    [Fact]
    public async Task Throwing_stop_callback_still_cancels_and_removes_worker_prompt()
    {
        var permission = _shell.Chat.RequestWorkerPermissionAsync("Run?", "Worker", "Parent", false,
            () => throw new AggregateException("Fixture cancellation callback"), default);
        Click(WorkerDialog, "Stop worker");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Until(() => !_shell.Chat.HasModalUi);
    }

    [Fact]
    public async Task Worker_lifecycle_stop_from_permission_cancels_only_that_job_and_reports_its_owner()
    {
        using var foreground = new CancellationTokenSource(); _shell.Chat.SetModelCancellation(foreground);
        await using var work = new CliHostedWork(default);
        CliWorkerReport? report = null; CliWorkers? workers = null;
        var parent = new CliWorkerParent(new("project-a/chat-a", "project-a"), "Parent A", Environment.CurrentDirectory,
            "", "fixture", "offline", null, false, true, "Fixture instructions");
        await using var lifetime = workers = new CliWorkers(work, default, (_, _) => Task.CompletedTask,
            async (run, _, token) =>
            {
                await _shell.Chat.RequestWorkerPermissionAsync("Run fixture?", run.Title, run.Owner.StateId,
                    run.Seed.FullPermissionMode, () => workers!.Stop(run.Owner, run.Id), token);
                return "Finished";
            }, (value, _) => { report = value; return Task.CompletedTask; });
        var before = HistoryCount;
        var worker = await workers.StartAsync(parent, "Checks", "Run offline checks", default);
        Click(WorkerDialog, "Stop worker");
        await workers.WaitAsync(parent.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = Assert.Single(workers.ForOwner(parent.Owner));
        Assert.Equal(CliWorkerStatus.Stopped, snapshot.Status); Assert.True(snapshot.Reported);
        Assert.NotNull(report); Assert.Equal(parent.Owner, report.Owner); Assert.Equal(worker.Id, report.Id);
        Assert.False(foreground.IsCancellationRequested); Assert.Equal(before, HistoryCount);
    }

    [Fact]
    public async Task Queued_worker_rechecks_live_policy_when_it_acquires_the_prompt_slot()
    {
        var first = _shell.Chat.RequestPermissionAsync("Foreground?"); Until(() => _shell.Chat.HasModalUi);
        var queued = _shell.Chat.RequestWorkerPermissionAsync("Queued worker?", "Worker", "Parent", true, () => { }, default);
        _policy = PermissionOverride.Ask;
        Click(Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Permission Request"), "Allow");
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Click(WorkerDialog, "Deny"); Assert.False(await queued.WaitAsync(TimeSpan.FromSeconds(3)));
    }
}
