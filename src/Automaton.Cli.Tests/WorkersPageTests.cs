using System.Collections.Concurrent;
using System.Reflection;
using Automaton.AI.Services;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkersPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly CliHostedWork _work = new(default);
    private readonly CliWorkers _workers;
    private readonly CliWorkerReports _reports = new(ConfigDatabase.Instance);
    private readonly ConcurrentBag<string> _states = [];
    private readonly List<string> _extraReceipts = [];
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CliWorkerPageScope? _scope = new(new("workers-page-parent-" + Guid.NewGuid().ToString("N")), "Parent A");
    private int _executions, _wakes;
    private bool _failDelivery;
    public WorkersPageTests()
    {
        Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi();
        _workers = new(_work, default, async (run, token) =>
        {
            _states.Add(run.StateId); var persistence = new CliConversationPersistence(run.StateId); await persistence.LoadStateAsync();
            Assert.True(await persistence.SaveStateAsync(run.Seed));
        }, async (_, progress, token) => { Interlocked.Increment(ref _executions); progress("Inspecting fixture"); await _release.Task.WaitAsync(token); return "UI fixture report"; },
            (report, token) => { if (_failDelivery) throw new IOException("Fixture delivery failure"); _reports.Enqueue(report, token); return Task.CompletedTask; });
        _shell.Workers.Configure(() => _scope, _workers, _reports, state => _shell.ShowLocalHistory(new(state), "workers", readOnly: true), () => _wakes++);
        Pump(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose()
    {
        _shell.Dispose(); _workers.DisposeAsync().AsTask().GetAwaiter().GetResult(); _work.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (var state in _states)
        {
            new ConversationPersistenceService(state).DeleteStateAndArchives();
            ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", state["workers/".Length..]));
            ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReportReceipts WHERE Id=@id", new SqliteParameter("@id", state["workers/".Length..]));
        }
        foreach (var id in _extraReceipts)
        {
            ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", id));
            ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReportReceipts WHERE Id=@id", new SqliteParameter("@id", id));
        }
        Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Press(Key key) { Tui.Top.ProcessKey(new(key, new())); Pump(); }
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump(); }
    private ListView List => _shell.Workers.Root.Subviews.OfType<ListView>().Single();
    private PageListItem[] Rows => List.Source?.ToList().Cast<PageListItem>().ToArray() ?? [];
    private string Current => Tui.Top.Subviews.OfType<ContentHost>().Single().Current!.Id;
    private async Task<CliWorkerSnapshot> Start()
    {
        var parent = new CliWorkerParent(_scope!.Owner, _scope.Name, Environment.CurrentDirectory, Environment.CurrentDirectory,
            "fixture", "offline", null, false, true, "Fixture system instructions");
        return await _workers.StartAsync(parent, "UI worker", "Explain the fixture", default);
    }
    private void Open(CliWorkerSnapshot worker)
    {
        UiActionTestDriver.ChooseShell("Workers"); Pump(); Assert.Equal("workers", Current);
        Until(() => Rows.Any(row => row.Key?.EndsWith(worker.Id) == true));
        List.SelectedItem = Array.FindIndex(Rows, row => row.Key?.EndsWith(worker.Id) == true); List.SetFocus();
    }
    private string[] Menu()
    {
        Click(_shell.Workers.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var dialog = _shell.Workers.Root.Subviews.OfType<Dialog>().Single();
        return Find(dialog).OfType<ListView>().Single().Source.ToList().Cast<object>().Select(item => item.ToString()!).ToArray();
    }
    private void Action(string title)
    {
        var entries = Menu(); var index = Array.IndexOf(entries, title); Assert.True(index >= 0, "Missing action: " + title);
        var dialog = _shell.Workers.Root.Subviews.OfType<Dialog>().Single(); var choices = Find(dialog).OfType<ListView>().Single();
        choices.SetFocus(); for (var i = 0; i < entries.Length && choices.SelectedItem != index; i++) choices.ProcessKey(new(Key.CursorDown, new()));
        choices.ProcessKey(new(Key.Enter, new())); Pump();
    }

    [Fact]
    public async Task Visible_worker_menu_stops_only_its_captured_job_and_keeps_foreground_running()
    {
        using var foreground = new CancellationTokenSource(); _shell.Chat.SetModelCancellation(foreground);
        var worker = await Start(); Open(worker); Action("Stop worker");
        await _workers.WaitAsync(worker.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(_workers.ForOwner(worker.Owner)).Status); Assert.False(foreground.IsCancellationRequested);
        Assert.Equal(1, _executions);
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public async Task Enter_opens_distinct_worker_details_with_captured_origin_and_model(int width, int height)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(width, height); Tui.Top.Frame = new(0, 0, width, height); Pump();
        typeof(AppShell).GetMethod("CheckNarrowTerminal", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_shell, null); Pump();
        var worker = await Start(); Open(worker); Press(Key.Enter); Until(() => _shell.Workers.HasActiveDialog);
        var dialog = _shell.Workers.Root.Subviews.OfType<Dialog>().Single();
        var content = Find(dialog).OfType<TextView>().Single(); var text = content.Text.ToString()!;
        Assert.Contains(worker.Id, text); Assert.Contains(worker.Owner.StateId, text); Assert.Contains("fixture / offline", text); Assert.Contains("Explain the fixture", text);
        Assert.True(content.ReadOnly); Assert.False(content.AllowsTab); Assert.Equal(Colors.Dialog.Normal, dialog.ColorScheme.Normal);
        Assert.True(dialog.Frame.Width <= _shell.Workers.Root.Frame.Width); Assert.True(dialog.Frame.Height <= _shell.Workers.Root.Frame.Height);
        if (width == 50) Assert.True(dialog.Frame.Width >= 45);
        Press(Key.Esc); Assert.False(_shell.Workers.HasActiveDialog);
    }

    [Fact]
    public async Task Running_history_is_read_only_and_returns_to_workers()
    {
        var worker = await Start(); Open(worker); var resumed = 0; _shell.History.OpenRequested = _ => { resumed++; return Task.CompletedTask; };
        Action("Saved history (read only)"); Until(() => Current == "history");
        Until(() => Find(_shell.History.Root).OfType<ListView>().Single().Source?.Count > 0);
        Click(_shell.History.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var menu = _shell.History.Root.Subviews.OfType<Dialog>().Single();
        Assert.DoesNotContain("Resume chat", Find(menu).OfType<ListView>().Single().Source.ToList().Cast<object>().Select(item => item.ToString()));
        Press(Key.Esc); Assert.Equal(0, resumed); Assert.True(_workers.IsRunningState(worker.StateId));
        Click(_shell.History.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Back")); Until(() => Current == "workers");
    }

    [Fact]
    public async Task Failed_delivery_can_be_retried_from_the_visible_menu_without_reexecution()
    {
        _failDelivery = true; _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        Open(worker); _failDelivery = false; Action("Retry report delivery");
        Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.True(Assert.Single(_workers.ForOwner(worker.Owner)).Reported); Assert.NotNull(_reports.Peek(worker.Owner)); Assert.Equal(1, _executions);
    }

    [Fact]
    public async Task Clearing_finished_records_preserves_saved_chats_and_durable_reports()
    {
        _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        Open(worker); Action("Clear finished records"); Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.Empty(_workers.ForOwner(worker.Owner)); Assert.NotNull(_reports.Peek(worker.Owner));
        Assert.NotNull(await new CliConversationPersistence(worker.StateId).LoadStateAsync());
        _shell.Workers.Refresh(); Until(() => Rows.Any(row => row.Key?.EndsWith(worker.Id) == true && row.Text.Contains("Saved worker")));
        Assert.Contains(Rows, row => row.Text.Contains("Saved worker"));
    }

    [Fact]
    public async Task Parent_change_while_actions_are_open_cannot_stop_the_previous_rows_worker()
    {
        var worker = await Start(); Open(worker); var entries = Menu();
        _scope = new(new("another/parent", "another-project"), "Other parent");
        var choices = Find(_shell.Workers.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
        var index = Array.IndexOf(entries, "Stop worker"); choices.SetFocus(); for (var i = 0; i < index; i++) choices.ProcessKey(new(Key.CursorDown, new()));
        choices.ProcessKey(new(Key.Enter, new())); Pump(); Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.True(_workers.IsRunningState(worker.StateId));
    }

    [Fact]
    public async Task Menu_stop_keeps_its_captured_worker_when_list_selection_changes()
    {
        var first = await Start(); var second = await Start(); Open(first); var entries = Menu();
        List.SelectedItem = Array.FindIndex(Rows, row => row.Key?.EndsWith(second.Id) == true);
        var choices = Find(_shell.Workers.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
        var index = Array.IndexOf(entries, "Stop worker"); choices.SetFocus(); for (var i = 0; i < index; i++) choices.ProcessKey(new(Key.CursorDown, new()));
        choices.ProcessKey(new(Key.Enter, new())); Pump(); await _workers.WaitAsync(first.Owner, first.Id).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CliWorkerStatus.Stopped, _workers.ForOwner(first.Owner).Single(worker => worker.Id == first.Id).Status);
        Assert.True(_workers.IsRunningState(second.StateId));
    }

    [Fact]
    public async Task Deferred_retry_only_requeues_the_selected_receipt()
    {
        _release.SetResult(); var first = await Start(); var second = await Start();
        await _workers.WaitAsync(first.Owner, first.Id); await _workers.WaitAsync(second.Owner, second.Id);
        _reports.Defer(_reports.Peek(first.Owner)!); _reports.Defer(_reports.Peek(first.Owner)!);
        Open(first); Action("Retry report delivery"); Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.Equal(first.Id, _reports.Peek(first.Owner)!.Id); Assert.Equal(1, _wakes);
        Assert.Equal(CliWorkerReportStatus.Deferred, _reports.ForOwner(first.Owner).Single(item => item.Id == second.Id).Status);
    }

    [Fact]
    public async Task Interrupted_report_requires_review_and_explicit_confirmation_before_acknowledgement()
    {
        _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        var claim = _reports.TryClaim(worker.Owner, worker.Id, _ => { })!; _reports.Finish(claim, false);
        Open(worker); Action("Acknowledge interrupted report"); Until(() => _shell.Workers.HasActiveDialog);
        Assert.Contains("UI fixture report", Find(_shell.Workers.Root).OfType<TextView>().Single().Text.ToString());
        await UiActionTestDriver.ConfirmAsync(_shell.Workers, "Acknowledge");
        Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.Equal(CliWorkerReportStatus.Reviewed, Assert.Single(_reports.ForOwner(worker.Owner)).Status);
        Assert.Null(_reports.ReadForOwner(worker.Owner, worker.Id)); Assert.Equal(1, _executions);
        Assert.NotNull(await new CliConversationPersistence(worker.StateId).LoadStateAsync());
    }

    [Fact]
    public async Task Cancelling_acknowledgement_preserves_the_interrupted_report()
    {
        _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        _reports.Finish(_reports.TryClaim(worker.Owner, worker.Id, _ => { })!, false);
        Open(worker); Action("Acknowledge interrupted report"); Until(() => _shell.Workers.HasActiveDialog);
        await UiActionTestDriver.ConfirmAsync(_shell.Workers, "Cancel");
        Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.Equal(CliWorkerReportStatus.Interrupted, Assert.Single(_reports.ForOwner(worker.Owner)).Status);
        Assert.NotNull(_reports.ReadForOwner(worker.Owner, worker.Id));
    }

    [Fact]
    public async Task Acknowledged_saved_reports_are_hidden_until_requested_and_remain_browsable()
    {
        _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        _reports.Finish(_reports.TryClaim(worker.Owner, worker.Id, _ => { })!, true); _workers.ClearFinished(worker.Owner);
        UiActionTestDriver.ChooseShell("Workers"); Pump(); Until(() => Rows.Any(row => row.Text.Contains("No workers")));
        Action("Show acknowledged reports"); Until(() => Rows.Any(row => row.Key?.EndsWith(worker.Id) == true));
        Assert.Contains("Completed", Assert.Single(Rows).Text);
        Action("Saved history (read only)"); Until(() => Current == "history"); Assert.True(_workers.ForOwner(worker.Owner).Count == 0);
    }

    [Fact]
    public async Task Bare_letters_do_not_stop_or_clear_workers_and_global_overlay_blocks_page_controls()
    {
        var worker = await Start(); Open(worker); var original = _shell.Workers.ActionCompletion;
        foreach (var key in "srcamenpb") Press((Key)key); Assert.Same(original, _shell.Workers.ActionCompletion); Assert.True(_workers.IsRunningState(worker.StateId));
        using var stop = new CancellationTokenSource(); var prompt = _shell.Chat.RequestPermissionAsync("Foreground permission", stop.Token);
        Until(() => _shell.Chat.HasModalUi);
        Click(_shell.Workers.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        Assert.Empty(_shell.Workers.Root.Subviews.OfType<Dialog>()); Assert.True(_workers.IsRunningState(worker.StateId));
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompt);
    }

    [Fact]
    public void Peer_or_missing_parent_shows_an_explanation_instead_of_other_local_workers()
    {
        _scope = null; UiActionTestDriver.ChooseShell("Workers"); Pump(); Until(() => Rows.Any(row => row.Text.Contains("Open a local parent")));
        Assert.All(Rows, row => Assert.Null(row.Tag));
    }

    [Fact]
    public async Task Archiving_from_Actions_preserves_duplicate_protection_and_read_only_saved_history()
    {
        _release.SetResult(); var worker = await Start(); await _workers.WaitAsync(worker.Owner, worker.Id);
        var report = _reports.Peek(worker.Owner)!; _reports.Finish(_reports.TryClaim(worker.Owner, worker.Id, _ => { })!, true);
        Open(worker); Action("Archive acknowledged receipts"); Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.True(_reports.FindReceipt(worker.Owner, worker.Id)!.Archived); Assert.Empty(_reports.ForOwner(worker.Owner));
        _reports.Enqueue(report); Assert.Null(_reports.Peek(worker.Owner)); Assert.Equal(1, _executions);
        _shell.Workers.Refresh(); Until(() => Rows.Any(row => row.Text.Contains("Archived Completed")));
        Action("Clear finished records"); Until(() => _workers.ForOwner(worker.Owner).Count == 0);
        Action("Archived receipts"); Until(() => Rows.Any(row => row.Key?.EndsWith(worker.Id) == true));
        var entries = Menu(); Assert.DoesNotContain("Stop worker", entries); Assert.DoesNotContain("Retry report delivery", entries);
        Assert.DoesNotContain("Acknowledge interrupted report", entries); Press(Key.Esc);
        List.SetFocus(); Press(Key.Enter); Until(() => _shell.Workers.HasActiveDialog);
        Assert.Contains("duplicate delivery remains blocked", Find(_shell.Workers.Root).OfType<TextView>().Single().Text.ToString()); Press(Key.Esc);
        Action("Saved history (read only)"); Until(() => Current == "history");
        Assert.NotNull(await new CliConversationPersistence(worker.StateId).LoadStateAsync());
        Click(_shell.History.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Back")); Until(() => Current == "workers");
        Action("Back to live workers"); Until(() => Rows.Any(row => row.Text.Contains("No workers")));
    }

    private string CompleteReceipt(CliWorkerOwner owner)
    {
        var id = Guid.NewGuid().ToString("N"); _extraReceipts.Add(id);
        _reports.Enqueue(new(id, owner, "workers/" + id, "Paged receipt", CliWorkerStatus.Succeeded, "Fixture result", Environment.CurrentDirectory, "fixture", "offline"));
        _reports.Finish(_reports.TryClaim(owner, id, _ => { })!, true); return id;
    }

    [Fact]
    public void Archived_receipts_use_bounded_pages_with_visible_next_previous_and_return_actions()
    {
        var ids = Enumerable.Range(0, 52).Select(_ => CompleteReceipt(_scope!.Owner)).ToArray();
        _reports.ArchiveAcknowledged(_scope!.Owner); UiActionTestDriver.ChooseShell("Workers"); Pump();
        Action("Archived receipts"); Until(() => Rows.Count(row => row.Tag != null) == 50);
        Assert.Equal(50, Rows.Length); Assert.All(Rows, row => Assert.Contains(ids, id => row.Key!.EndsWith(id)));
        Action("Next receipt page"); Until(() => Rows.Length == 2 && Rows.All(row => row.Tag != null));
        var last = Rows.Select(row => row.Key).ToArray();
        var entries = Menu(); Assert.DoesNotContain("Next receipt page", entries); Assert.Contains("Previous receipt page", entries); Press(Key.Esc);
        Action("Previous receipt page"); Until(() => Rows.Length == 50); Assert.DoesNotContain(Rows, row => last.Contains(row.Key));
        Action("Back to live workers"); Until(() => Rows.Any(row => row.Text.Contains("No workers")));
    }

    [Fact]
    public void Parent_change_while_archive_menu_is_open_cannot_archive_the_previous_parent()
    {
        var owner = _scope!.Owner; var id = CompleteReceipt(owner); UiActionTestDriver.ChooseShell("Workers"); Pump();
        var entries = Menu(); _scope = new(new("another/parent", "another-project"), "Parent B");
        var choices = Find(_shell.Workers.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
        choices.SelectedItem = Array.IndexOf(entries, "Archive acknowledged receipts"); choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Pump();
        Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.False(_reports.FindReceipt(owner, id)!.Archived); Assert.Empty(_reports.ArchivedForOwner(owner).Items);
    }

    [Fact]
    public void Changing_parent_from_archive_page_resets_pagination_and_never_shows_the_old_owner()
    {
        for (var i = 0; i < 51; i++) CompleteReceipt(_scope!.Owner);
        _reports.ArchiveAcknowledged(_scope!.Owner); UiActionTestDriver.ChooseShell("Workers"); Pump();
        Action("Archived receipts"); Until(() => Rows.Length == 50); Action("Next receipt page"); Until(() => Rows.Length == 1 && Rows[0].Tag != null);
        var other = new CliWorkerOwner("other-parent-" + Guid.NewGuid().ToString("N")); var id = CompleteReceipt(other); _reports.ArchiveAcknowledged(other);
        _scope = new(other, "Other parent"); _shell.Workers.Refresh(); Until(() => Rows.Length == 1 && Rows[0].Key?.EndsWith(id) == true);
        var entries = Menu(); Assert.DoesNotContain("Previous receipt page", entries); Assert.DoesNotContain("Next receipt page", entries); Press(Key.Esc);
    }
}
