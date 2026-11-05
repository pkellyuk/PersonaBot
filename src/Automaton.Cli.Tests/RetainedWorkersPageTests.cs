using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class RetainedWorkersPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cli-retained-ui-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly CliHostedWork _work = new(default);
    private readonly CliWorkers _workers;
    private readonly CliWorkerReports _reports;
    private readonly AppShell _shell = new();
    private readonly CliWorkerOwner _owner = new("missing-parent", "missing-project");
    private readonly List<string> _history = [];
    private readonly string _first, _second;
    private int _executions, _deliveries, _wakes;
    public RetainedWorkersPageTests()
    {
        Directory.CreateDirectory(_folder); _database = new(Path.Combine(_folder, "configcli.db")); _reports = new(_database);
        var store = new CliWorkerStore(_database);
        CliWorkerSnapshot Record(string title)
        {
            var id = Guid.NewGuid().ToString("N"); return new(id, _owner, "workers/" + id, title, "Offline saved brief", CliWorkerStatus.Running,
                "Running", DateTimeOffset.UtcNow, null, null, false, null, _folder, "fixture", "offline", true);
        }
        var first = Record("Interrupted first"); var second = Record("Interrupted second"); _first = first.Id; _second = second.Id; store.Save(first, true); store.Save(second, true);
        _workers = new(_work, default, (_, _) => throw new Exception("No seeding"), (_, _, _) => { _executions++; throw new Exception("No execution"); }, (_, _) => { _deliveries++; throw new Exception("No automatic delivery"); }, store);
        Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous);
        _shell.Workers.Configure(() => null, _workers, _reports, state => _history.Add(state), () => _wakes++);
        UiActionTestDriver.ChooseShell("Workers"); Until(() => Rows.Any(row => row.Text.Contains("Open a local parent")));
        Action("Retained workers and reports (all parents)"); Until(() => Rows.Count(row => row.Tag != null) == 2);
    }
    public void Dispose()
    {
        _shell.Dispose(); _workers.DisposeAsync().AsTask().GetAwaiter().GetResult(); _work.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); _database.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true);
    }
    private static IEnumerable<View> Find(View root) => root.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump(); }
    private ListView List => _shell.Workers.Root.Subviews.OfType<ListView>().Single();
    private PageListItem[] Rows => List.Source?.ToList().Cast<PageListItem>().ToArray() ?? [];
    private void Select(string id) { Until(() => Rows.Any(row => row.Key?.EndsWith(id) == true)); List.SelectedItem = Array.FindIndex(Rows, row => row.Key?.EndsWith(id) == true); List.SetFocus(); }
    private void Action(string title)
    {
        Click(_shell.Workers.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var choices = Find(_shell.Workers.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single(); var items = choices.Source.ToList().Cast<object>().Select(item => item.ToString()).ToArray();
        var index = Array.IndexOf(items, title); Assert.True(index >= 0, "Missing action " + title); choices.SelectedItem = index; choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Pump();
    }
    private void Confirm()
    {
        UiActionTestDriver.ConfirmAsync(_shell.Workers, "Acknowledge").GetAwaiter().GetResult();
        Until(() => _shell.Workers.ActionCompletion.IsCompleted); Pump();
    }
    private CliWorkerReport Report(string state = "another-missing-parent")
    {
        var id = Guid.NewGuid().ToString("N"); var report = new CliWorkerReport(id, new(state), "workers/" + id, "Orphan report", CliWorkerStatus.Succeeded, "Saved result to inspect", _folder, "fixture", "offline"); _reports.Enqueue(report); return report;
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public void Restored_worker_details_and_history_are_accessible_without_a_parent_chat(int width, int height)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(width, height); Tui.Top.Frame = new(0, 0, width, height); Pump(); Select(_first); Tui.Top.ProcessKey(new(Key.Enter, new()));
        Until(() => Find(_shell.Workers.Root).OfType<TextView>().Any()); var text = Find(_shell.Workers.Root).OfType<TextView>().Single(); Assert.True(text.ReadOnly); Assert.True(text.WordWrap);
        Assert.Contains("outcomes may be unknown", text.Text.ToString()); Assert.Contains("missing-parent", text.Text.ToString());
        _shell.Workers.HandleDialogKeys(new(new(Key.Esc, new()))); Pump(); Action("Saved history (read only)"); Until(() => _shell.Workers.ActionCompletion.IsCompleted);
        Assert.Equal("workers/" + _first, Assert.Single(_history)); Assert.Equal(0, _executions + _deliveries + _wakes);
    }

    [Fact]
    public void Acknowledging_a_recovered_worker_allows_only_that_finished_record_to_be_cleared_without_delivery()
    {
        Select(_first); Action("Acknowledge recovered worker"); Confirm(); Assert.True(_workers.ForOwner(_owner).Single(worker => worker.Id == _first).Reviewed);
        Select(_first); Action("Clear finished record"); Until(() => _workers.ForOwner(_owner).Count == 1);
        Assert.Equal(_second, Assert.Single(_workers.ForOwner(_owner)).Id); Assert.Empty(_reports.RetainedAcrossParents()); Assert.Equal(0, _executions + _deliveries + _wakes);
        Assert.Equal(_second, Assert.Single(new CliWorkerStore(_database).Load()).Id);
    }

    [Theory]
    [InlineData("Queued")]
    [InlineData("Deferred")]
    [InlineData("Interrupted")]
    public void Orphan_report_review_requires_confirmation_and_preserves_duplicate_protection(string state)
    {
        var report = Report();
        if (state == "Deferred") _reports.Defer(report);
        if (state == "Interrupted") _reports.Finish(_reports.TryClaim(report.Owner, report.Id, _ => { })!, false);
        _shell.Workers.Refresh(); Select(report.Id); Action("Acknowledge retained report");
        Assert.NotNull(_reports.ReadForOwner(report.Owner, report.Id)); Confirm();
        Assert.Equal(CliWorkerReportStatus.Reviewed, _reports.FindReceipt(report.Owner, report.Id)!.Status); Assert.Null(_reports.ReadForOwner(report.Owner, report.Id));
        _reports.Enqueue(report); Assert.Equal(CliWorkerReportStatus.Reviewed, _reports.FindReceipt(report.Owner, report.Id)!.Status); Assert.Equal(0, _executions + _deliveries + _wakes);
    }

    [Fact]
    public void A_report_claimed_while_review_is_open_cannot_be_acknowledged_as_queued()
    {
        var report = Report(); _shell.Workers.Refresh(); Select(report.Id); Action("Acknowledge retained report");
        var claim = _reports.TryClaim(report.Owner, report.Id, _ => { }); Assert.NotNull(claim); Confirm();
        Assert.Equal(CliWorkerReportStatus.Processing, _reports.FindReceipt(report.Owner, report.Id)!.Status); Assert.NotNull(_reports.ReadForOwner(report.Owner, report.Id));
        _reports.Finish(claim!, false); Assert.Equal(0, _executions + _deliveries + _wakes);
    }

    [Fact]
    public void All_parent_retention_is_paged_and_can_return_to_the_current_parent_view()
    {
        for (var i = 0; i < 52; i++) Report("missing-" + i.ToString("D2")); _shell.Workers.Refresh(); Until(() => Rows.Count(row => row.Tag != null) == 50);
        var first = Rows.Select(row => row.Key).ToArray(); Action("Next retained page"); Until(() => Rows.Count(row => row.Tag != null) == 4);
        Assert.DoesNotContain(Rows, row => first.Contains(row.Key)); Action("Previous retained page"); Until(() => Rows.Count(row => row.Tag != null) == 50);
        Action("Back to current parent"); Until(() => Rows.Any(row => row.Text.Contains("Open a local parent")));
    }
}
