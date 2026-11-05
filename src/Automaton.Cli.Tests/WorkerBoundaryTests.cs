using System.Collections.Concurrent;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkerBoundaryTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) await Task.Delay(5); Assert.True(ready()); }

    [Fact]
    public async Task Worker_captures_model_folder_instructions_and_permission_without_copying_parent_history()
    {
        await using var fixture = new Fixture(); var parent = fixture.Parent;
        var worker = await fixture.Workers.StartAsync(parent, "Test worker", "Do the focused checks", default);
        await fixture.Workers.WaitAsync(parent.Owner, worker.Id);
        var run = Assert.Single(fixture.Seeds);
        Assert.Equal(parent.Directory, run.Seed.Directory); Assert.Equal(parent.Worktree, run.Seed.Worktree);
        Assert.Equal("provider-a", run.Seed.SelectedProviderKey); Assert.Equal("model-a", run.Seed.SelectedModelId);
        Assert.Equal("low", run.Seed.ReasoningEffort); Assert.False(run.Seed.FullPermissionMode);
        Assert.StartsWith("workers/", run.StateId); Assert.Equal("background-worker", run.Seed.Agent);
        Assert.Contains("Original instructions", run.Seed.Messages[0].Content);
        Assert.Equal("Do the focused checks", run.Seed.Messages[1].Content); Assert.Equal("user", run.Seed.Messages[1].Role);
        Assert.Equal(2, run.Seed.Messages.Count);
        Assert.Equal("system", run.Seed.Messages[0].Role); Assert.Equal(12, run.Seed.CompressionSettings!.RecentMessagesToKeep);
        var saved = Assert.Single(fixture.Workers.ForOwner(parent.Owner));
        Assert.Equal(CliWorkerStatus.Succeeded, saved.Status); Assert.True(saved.Reported); Assert.NotNull(saved.FinishedAt);
        Assert.Equal(parent.Owner, Assert.Single(fixture.Reports).Owner);
        Assert.Equal(parent.Directory, fixture.Reports.Single().Directory); Assert.Equal("model-a", saved.Model); Assert.Equal("provider-a", saved.Provider);
    }

    [Fact]
    public async Task Worker_has_an_independent_budget_and_does_not_inherit_a_disposed_foreground_scope()
    {
        var entered = Signal(); var release = Signal(); IExecutionBudget? seen = null; IExecutionBudget? reportBudget = null;
        await using var fixture = new Fixture(execute: async (_, _, token) => { seen = ExecutionBudgetScope.Current; entered.SetResult(); await release.Task.WaitAsync(token); seen!.Check(); return "Done"; },
            report: (_, _) => { reportBudget = ExecutionBudgetScope.Current; return Task.CompletedTask; });
        CliWorkerSnapshot worker;
        await using (var foreground = new CliExecutionBudget(new(1, 1, 100), default))
        {
            using var scope = ExecutionBudgetScope.Enter(foreground);
            worker = await fixture.Workers.StartAsync(fixture.Parent, "Independent", "Work independently", default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.NotSame(foreground, seen);
        }
        Assert.False(seen!.Token.IsCancellationRequested); release.SetResult(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Null(reportBudget); Assert.Equal(CliWorkerStatus.Succeeded, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status);
    }

    [Fact]
    public async Task Concurrent_admission_reserves_the_per_parent_limit_before_seeding_finishes()
    {
        var seedGate = Signal(); var executeGate = Signal();
        await using var fixture = new Fixture(seed: (_, token) => seedGate.Task.WaitAsync(token), execute: async (_, _, token) => { await executeGate.Task.WaitAsync(token); return "Done"; });
        var starts = Enumerable.Range(0, 24).Select(async index =>
        {
            try { return await fixture.Workers.StartAsync(fixture.Parent, "Worker " + index, "Brief", default); }
            catch (InvalidOperationException) { return null; }
        }).ToArray();
        await Until(() => fixture.Seeds.Count == 3); Assert.Equal(3, fixture.Workers.ForOwner(fixture.Parent.Owner).Count);
        seedGate.SetResult(); var results = await Task.WhenAll(starts); Assert.Equal(3, results.Count(worker => worker != null));
        executeGate.SetResult(); await Task.WhenAll(results.Where(worker => worker != null).Select(worker => fixture.Workers.WaitAsync(fixture.Parent.Owner, worker!.Id)));
    }

    [Fact]
    public async Task Global_capacity_is_bounded_across_distinct_owners()
    {
        var gate = Signal(); await using var fixture = new Fixture(execute: async (_, _, token) => { await gate.Task.WaitAsync(token); return "Done"; });
        for (var i = 0; i < CliWorkers.MaximumRunning; i++)
            await fixture.Workers.StartAsync(fixture.Parent with { Owner = new("chat-" + i, "project-a") }, "Worker", "Brief", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Workers.StartAsync(fixture.Parent with { Owner = new("overflow", "project-a") }, "Worker", "Brief", default));
        Assert.Equal(CliWorkers.MaximumRunning, fixture.Seeds.Count); gate.SetResult();
    }

    [Theory]
    [InlineData("other-project")]
    [InlineData("other-state")]
    public async Task Stop_wait_and_clear_are_scoped_to_the_exact_owner(string mismatch)
    {
        var entered = Signal(); await using var fixture = new Fixture(execute: async (_, _, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return "Unused"; });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Scoped worker", "Brief", default); await entered.Task;
        var wrong = mismatch == "other-project" ? fixture.Parent.Owner with { ProjectId = "project-b" } : fixture.Parent.Owner with { StateId = "chat-b" };
        Assert.Empty(fixture.Workers.ForOwner(wrong)); Assert.False(fixture.Workers.Stop(wrong, worker.Id));
        Assert.Throws<KeyNotFoundException>(() => { _ = fixture.Workers.WaitAsync(wrong, worker.Id); });
        Assert.True(fixture.Workers.Stop(fixture.Parent.Owner, worker.Id)); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status);
        Assert.Equal(0, fixture.Workers.ClearFinished(wrong)); Assert.Equal(1, fixture.Workers.ClearFinished(fixture.Parent.Owner));
        Assert.False(fixture.Workers.Stop(fixture.Parent.Owner, worker.Id));
    }

    [Fact]
    public async Task Failed_delivery_is_retained_and_retry_uses_the_same_report_identity_without_running_work_again()
    {
        var attempts = new ConcurrentQueue<string>(); var executeCount = 0;
        await using var fixture = new Fixture(execute: (_, _, _) => { executeCount++; return Task.FromResult<string?>("Done"); },
            report: (report, _) => { attempts.Enqueue(report.Id); return attempts.Count == 1 ? Task.FromException(new IOException("Fixture delivery failure")) : Task.CompletedTask; });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Report retry", "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        var pending = Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)); Assert.False(pending.Reported); Assert.NotNull(pending.ReportError);
        Assert.Equal(0, fixture.Workers.ClearFinished(fixture.Parent.Owner));
        await Task.WhenAll(fixture.Workers.RetryReportAsync(fixture.Parent.Owner, worker.Id, default), fixture.Workers.RetryReportAsync(fixture.Parent.Owner, worker.Id, default));
        Assert.Equal(1, executeCount); Assert.Equal(new[] { worker.Id, worker.Id }, attempts.ToArray());
        Assert.True(Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Reported);
        Assert.Equal(1, fixture.Workers.ClearFinished(fixture.Parent.Owner));
    }

    [Fact]
    public async Task Failed_seed_never_launches_execution_and_releases_running_capacity()
    {
        var fail = true; var executions = 0;
        await using var fixture = new Fixture(seed: (_, _) => fail ? Task.FromException(new IOException("Fixture seed failure")) : Task.CompletedTask,
            execute: (_, _, _) => { executions++; return Task.FromResult<string?>("Done"); });
        await Assert.ThrowsAsync<IOException>(() => fixture.Workers.StartAsync(fixture.Parent, "Will fail", "Brief", default));
        Assert.Equal(0, executions); Assert.Equal(CliWorkerStatus.Failed, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status);
        Assert.False(fixture.Workers.ForOwner(fixture.Parent.Owner).Single().ReportRequired);
        Assert.Equal(1, fixture.Workers.ClearFinished(fixture.Parent.Owner));
        fail = false; var worker = await fixture.Workers.StartAsync(fixture.Parent, "Next worker", "Brief", default);
        await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id); Assert.Equal(1, executions);
    }

    [Fact]
    public async Task Shutdown_cancels_and_drains_the_worker_without_starting_a_parent_report()
    {
        var entered = Signal(); var cancelled = false;
        await using var fixture = new Fixture(execute: async (_, _, token) =>
        { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled = token.IsCancellationRequested; } return "Unused"; });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Shutdown", "Brief", default); await entered.Task;
        await fixture.Workers.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(cancelled); Assert.Empty(fixture.Reports); Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Workers.StartAsync(fixture.Parent, "Too late", "Brief", default));
    }

    [Fact]
    public async Task Cancelled_seeding_is_not_later_launched()
    {
        var entered = Signal(); var executions = 0;
        await using var fixture = new Fixture(seed: async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); },
            execute: (_, _, _) => { executions++; return Task.FromResult<string?>("Unused"); });
        using var request = new CancellationTokenSource(); var start = fixture.Workers.StartAsync(fixture.Parent, "Cancel start", "Brief", request.Token);
        await entered.Task; request.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(0, executions); Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("nested")]
    [InlineData("title")]
    [InlineData("brief")]
    [InlineData("folder")]
    [InlineData("model")]
    [InlineData("system")]
    public async Task Invalid_or_unsupported_start_is_refused_before_persistence(string condition)
    {
        await using var fixture = new Fixture(); var parent = fixture.Parent; var title = "Worker"; var brief = "Brief";
        if (condition == "local") parent = parent with { IsCloud = false };
        if (condition == "nested") parent = parent with { Owner = new("workers/parent-worker") };
        if (condition == "title") title = "bad\nlabel";
        if (condition == "brief") brief = new('x', CliWorkers.MaximumBriefCharacters + 1);
        if (condition == "folder") parent = parent with { Directory = "relative/folder" };
        if (condition == "model") parent = parent with { Model = "" };
        if (condition == "system") parent = parent with { SystemInstructions = new('x', 262_145) };
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Workers.StartAsync(parent, title, brief, default));
        Assert.Empty(fixture.Seeds); Assert.Empty(fixture.Workers.ForOwner(parent.Owner));
    }

    [Fact]
    public async Task Worker_seed_uses_the_real_CLI_persistence_without_granting_full_permission()
    {
        CliWorkerRun? seeded = null;
        await using var fixture = new Fixture(seed: async (run, token) =>
        {
            seeded = run; var persistence = new CliConversationPersistence(run.StateId); await persistence.LoadStateAsync();
            using var lease = await persistence.BeginTurnAsync(token); Assert.True(await persistence.SaveStateAsync(run.Seed));
        });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Saved worker", "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync(); Assert.NotNull(saved);
        Assert.False(saved.FullPermissionMode); Assert.Equal("model-a", saved.SelectedModelId); Assert.Equal("provider-a", saved.SelectedProviderKey);
        Assert.Equal(2, saved.Messages.Count); Assert.Equal(seeded!.Seed.Messages[0].Content, saved.Messages[0].Content);
        Assert.Equal("Brief", saved.Messages[1].Content); Assert.Equal("user", saved.Messages[1].Role);
    }

    [Fact]
    public async Task Managed_work_is_drained_before_a_worker_is_marked_finished_or_its_report_is_delivered()
    {
        IModelExecution? operation = null; var entered = Signal();
        await using var fixture = new Fixture(execute: (_, _, token) =>
        {
            operation = ExecutionBudgetScope.Current!.BeginModel([], [], 10, token); ExecutionBudgetScope.Current.BeforeModelRequest();
            entered.SetResult(); return Task.FromResult<string?>("Returned too soon");
        });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Drain", "Brief", default); await entered.Task;
        try
        {
            await Until(() => operation!.Token.IsCancellationRequested);
            Assert.True(Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).IsRunning); Assert.Empty(fixture.Reports);
        }
        finally { operation!.Dispose(); }
        await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(CliWorkerStatus.Failed, Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Status); Assert.Single(fixture.Reports);
    }

    [Fact]
    public async Task Shutdown_also_drains_a_retry_that_was_already_delivering()
    {
        var entered = Signal(); var attempts = 0; var cancelled = false;
        await using var fixture = new Fixture(report: async (_, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("Fixture initial failure");
            entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled = token.IsCancellationRequested; }
        });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Retry shutdown", "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        var retry = fixture.Workers.RetryReportAsync(fixture.Parent.Owner, worker.Id, default); await entered.Task;
        await fixture.Workers.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); await retry;
        Assert.True(cancelled); Assert.False(Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner)).Reported);
    }

    [Fact]
    public async Task Retained_history_is_bounded_and_only_acknowledged_reports_can_be_cleared()
    {
        await using var fixture = new Fixture();
        for (var i = 0; i < CliWorkers.MaximumRecords; i++)
        { var worker = await fixture.Workers.StartAsync(fixture.Parent, "Completed " + i, "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Workers.StartAsync(fixture.Parent, "Overflow", "Brief", default));
        Assert.Equal(CliWorkers.MaximumRecords, fixture.Workers.ClearFinished(fixture.Parent.Owner));
        var next = await fixture.Workers.StartAsync(fixture.Parent, "After clear", "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, next.Id);
        Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner));
    }

    [Fact]
    public async Task Stop_remains_visible_while_uncooperative_execution_drains_and_late_progress_cannot_undo_it()
    {
        var entered = Signal(); var release = Signal(); Action<string>? progress = null;
        await using var fixture = new Fixture(execute: async (_, update, token) =>
        { progress = update; entered.SetResult(); await release.Task; token.ThrowIfCancellationRequested(); return "Unused"; });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Stop visibility", "Brief", default); await entered.Task;
        try
        {
            Assert.True(fixture.Workers.Stop(fixture.Parent.Owner, worker.Id)); progress!("Late output");
            var stopping = Assert.Single(fixture.Workers.ForOwner(fixture.Parent.Owner));
            Assert.True(stopping.IsRunning); Assert.Equal("Stopping", stopping.Activity); Assert.Empty(fixture.Reports);
        }
        finally { release.TrySetResult(); }
        await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(CliWorkerStatus.Stopped, fixture.Workers.ForOwner(fixture.Parent.Owner).Single().Status);
    }

    [Fact]
    public async Task Observer_failures_do_not_fail_execution_and_reports_have_a_bounded_summary()
    {
        await using var fixture = new Fixture(execute: (_, _, _) => Task.FromResult<string?>(new string('x', CliWorkers.MaximumSummaryCharacters + 10)));
        fixture.Workers.Changed += () => throw new InvalidOperationException("Fixture observer failure");
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Bounded report", "Brief", default); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(CliWorkers.MaximumSummaryCharacters, Assert.Single(fixture.Reports).Summary.Length);
        Assert.True(fixture.Workers.ForOwner(fixture.Parent.Owner).Single().Reported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Throwing_cancellation_callbacks_do_not_skip_stop_or_shutdown_drain(bool shutdown)
    {
        var entered = Signal(); var callbackSeen = false;
        await using var fixture = new Fixture(execute: async (_, _, token) =>
        {
            var wait = Task.Delay(Timeout.Infinite, token);
            using var callback = token.Register(() => { callbackSeen = true; throw new InvalidOperationException("Fixture cancellation callback failure"); });
            entered.SetResult(); await wait; return "Unused";
        });
        var worker = await fixture.Workers.StartAsync(fixture.Parent, "Callback cancellation", "Brief", default); await entered.Task;
        if (shutdown) await fixture.Workers.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        else Assert.True(fixture.Workers.Stop(fixture.Parent.Owner, worker.Id));
        await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(callbackSeen); Assert.Equal(CliWorkerStatus.Stopped, fixture.Workers.ForOwner(fixture.Parent.Owner).Single().Status);
        Assert.Equal(shutdown ? 0 : 1, fixture.Reports.Count);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly ConcurrentQueue<CliWorkerRun> Seeds = new();
        internal readonly ConcurrentQueue<CliWorkerReport> Reports = new();
        internal readonly CliWorkerParent Parent;
        internal readonly CliWorkers Workers;
        private readonly CliHostedWork _work = new(default);
        internal Fixture(Func<CliWorkerRun, CancellationToken, Task>? seed = null,
            Func<CliWorkerRun, Action<string>, CancellationToken, Task<string?>>? execute = null,
            Func<CliWorkerReport, CancellationToken, Task>? report = null)
        {
            var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "worker-boundary", Guid.NewGuid().ToString("N"))).FullName;
            Parent = new(new("chat-a", "project-a"), "Parent A", folder, folder, "provider-a", "model-a", "low", false, true, "Original instructions",
                new() { ContextLimitTokens = 32768, RecentMessagesToKeep = 12, SummaryMaxCharacters = 6000 });
            Workers = new(_work, default,
                async (run, token) => { Seeds.Enqueue(run); if (seed != null) await seed(run, token); },
                execute ?? ((_, _, _) => Task.FromResult<string?>("Completed the brief.")),
                async (result, token) => { if (report != null) await report(result, token); Reports.Enqueue(result); });
        }
        public async ValueTask DisposeAsync() { await Workers.DisposeAsync(); await _work.DisposeAsync(); }
    }
}
