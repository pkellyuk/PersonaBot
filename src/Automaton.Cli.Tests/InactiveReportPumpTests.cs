using Automaton.Cli.Services;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class InactiveReportPumpTests
{
    [Fact]
    public async Task Dispatch_is_bounded_and_serializes_reports_for_each_parent()
    {
        await using var fixture = new Fixture(); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Execute = async (_, token) => await release.Task.WaitAsync(token);
        for (var i = 0; i < 7; i++) fixture.Enqueue("parent-" + i); fixture.Enqueue("parent-0");
        await fixture.Pump.DispatchAsync(); Assert.Equal(4, fixture.Pump.Active.Count);
        Assert.Equal(4, fixture.Pump.Active.Select(item => item.Owner.StateId).Distinct().Count());
        release.SetResult(); await fixture.Idle(); await fixture.Pump.DispatchAsync(); await fixture.Idle();
        await fixture.Pump.DispatchAsync(); await fixture.Idle(); Assert.Equal(8, fixture.Executed);
        Assert.Empty(fixture.Reports.PendingOwners());
    }

    [Fact]
    public async Task Background_dispatch_does_not_inherit_the_closing_foreground_budget()
    {
        await using var fixture = new Fixture(); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        object? seen = new(); fixture.Execute = async (_, token) => { seen = ExecutionBudgetScope.Current; entered.SetResult(); await release.Task.WaitAsync(token); };
        fixture.Enqueue("other-parent");
        await using (var budget = new CliExecutionBudget(CliExecutionLimits.Interactive, default))
        { using var scope = ExecutionBudgetScope.Enter(budget); await fixture.Pump.DispatchAsync(); }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Null(seen); Assert.Single(fixture.Pump.Active);
        release.SetResult(); await fixture.Idle();
    }

    [Fact]
    public async Task Shutdown_drains_active_work_before_releasing_opening_and_is_idempotent()
    {
        await using var fixture = new Fixture(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Execute = async (_, token) => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled.SetResult(); await cleanup.Task; } };
        var report = fixture.Enqueue("parent"); await fixture.Pump.DispatchAsync(); await entered.Task;
        var opening = fixture.Activity.BeginOpeningAsync("parent", default);
        var shutdown = fixture.Pump.DisposeAsync().AsTask(); await cancelled.Task;
        Assert.False(shutdown.IsCompleted); Assert.False(opening.IsCompleted);
        cleanup.SetResult(); await shutdown; using var lease = await opening; await fixture.Pump.DisposeAsync(); Assert.Empty(fixture.Pump.Active);
    }

    [Fact]
    public async Task Work_host_shutdown_cancels_the_child_even_without_pump_disposal_first()
    {
        await using var fixture = new Fixture(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cancelled = false;
        fixture.Execute = async (_, token) => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled = token.IsCancellationRequested; } };
        fixture.Enqueue("parent"); await fixture.Pump.DispatchAsync(); await entered.Task;
        await fixture.Host.DisposeAsync(); Assert.True(cancelled); Assert.Empty(fixture.Pump.Active);
    }

    [Fact]
    public async Task A_stale_or_wrong_parent_stop_target_cannot_cancel_another_report()
    {
        await using var fixture = new Fixture(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Execute = async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); };
        fixture.Enqueue("parent"); await fixture.Pump.DispatchAsync(); await entered.Task; var target = Assert.Single(fixture.Pump.Active);
        Assert.False(fixture.Pump.Stop(target with { Owner = new("other-parent") })); Assert.Single(fixture.Pump.Active);
        Assert.True(fixture.Pump.Stop(target)); await fixture.Idle(); Assert.False(fixture.Pump.Stop(target));
    }

    private static async Task Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) await Task.Delay(5); Assert.True(ready()); }
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "cli-report-pump-" + Guid.NewGuid().ToString("N"));
        private readonly ConfigDatabase _db;
        internal readonly CliWorkerReports Reports; internal readonly CliConversationActivity Activity = new();
        internal readonly CliHostedWork Host = new(default); internal readonly CliInactiveReportPump Pump;
        internal Func<CliWorkerReport, CancellationToken, Task> Execute = (_, _) => Task.CompletedTask;
        internal int Executed;
        internal Fixture()
        {
            Directory.CreateDirectory(_folder); _db = new(Path.Combine(_folder, "configcli.db")); Reports = new(_db);
            Pump = new(Reports, Activity, Host, async (report, _, _, token) =>
            {
                var claim = Reports.TryClaim(report.Owner, report.Id, _ => { }); if (claim == null) return;
                try { Interlocked.Increment(ref Executed); await Execute(report, token); Reports.Finish(claim, true); }
                catch { Reports.Finish(claim, false); throw; }
            }, default, automatic: false);
        }
        internal CliWorkerReport Enqueue(string state)
        {
            var id = Guid.NewGuid().ToString("N"); var report = new CliWorkerReport(id, new(state), "workers/" + id, "Fixture", CliWorkerStatus.Succeeded,
                "Fixture report", Environment.CurrentDirectory, "fixture", "model"); Reports.Enqueue(report); return report;
        }
        internal Task Idle() => Until(() => Pump.Active.Count == 0);
        public async ValueTask DisposeAsync() { await Pump.DisposeAsync(); await Host.DisposeAsync(); _db.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true); }
    }
}
