using Automaton.Cli.Services;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class WorkerRestartTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cli-worker-restart-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly CliWorkerStore _store;
    private readonly CliWorkerOwner _owner = new("projects/é-σ/parent", "project-one");
    public WorkerRestartTests() { Directory.CreateDirectory(_folder); _database = new(Path.Combine(_folder, "configcli.db")); _store = new(_database); }
    public void Dispose() { _database.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true); }
    private CliWorkerSnapshot Snapshot(CliWorkerStatus status, bool reported = false)
    {
        var id = Guid.NewGuid().ToString("N");
        return new(id, _owner, "workers/" + id, "Restart fixture", "Inspect the saved work", status, status.ToString(), DateTimeOffset.UtcNow,
            status is CliWorkerStatus.Starting or CliWorkerStatus.Running ? null : DateTimeOffset.UtcNow, status == CliWorkerStatus.Succeeded ? "Existing summary" : null,
            reported, null, _folder, "fixture", "offline", status != CliWorkerStatus.Starting);
    }
    private CliWorkerParent Parent => new(_owner, "Parent", _folder, _folder, "fixture", "offline", null, false, true, "Offline instructions");

    [Theory]
    [InlineData("Starting")]
    [InlineData("Running")]
    public async Task Interrupted_records_restore_as_stopped_without_seeding_executing_or_delivering(string statusName)
    {
        var status = Enum.Parse<CliWorkerStatus>(statusName);
        var before = Snapshot(status); _store.Save(before, insert: true); var calls = 0;
        await using var work = new CliHostedWork(default);
        await using var workers = new CliWorkers(work, default, (_, _) => { calls++; throw new Exception("Must not seed"); },
            (_, _, _) => { calls++; throw new Exception("Must not execute"); }, (_, _) => { calls++; throw new Exception("Must not deliver"); }, new(_database));
        var restored = Assert.Single(workers.ForOwner(_owner));
        Assert.Equal(0, calls); Assert.True(restored.Recovered); Assert.Equal(CliWorkerStatus.Stopped, restored.Status); Assert.False(restored.IsRunning);
        Assert.Equal(status == CliWorkerStatus.Running, restored.ReportRequired); Assert.False(restored.Reported); Assert.NotNull(restored.FinishedAt);
        Assert.Contains("restart", restored.Activity); await workers.WaitAsync(_owner, restored.Id);
        Assert.False(workers.Stop(_owner, restored.Id)); Assert.Equal(status == CliWorkerStatus.Starting ? 1 : 0, workers.ClearFinished(_owner));
    }

    [Theory]
    [InlineData("Succeeded", true)]
    [InlineData("Succeeded", false)]
    [InlineData("Failed", false)]
    [InlineData("Stopped", false)]
    public async Task Terminal_outcomes_survive_restart_and_only_explicit_retry_delivers_a_missing_report(string statusName, bool reported)
    {
        var status = Enum.Parse<CliWorkerStatus>(statusName);
        var before = Snapshot(status, reported); _store.Save(before, insert: true); var reports = new List<CliWorkerReport>();
        await using var work = new CliHostedWork(default);
        await using var workers = new CliWorkers(work, default, (_, _) => throw new Exception("Must not seed"), (_, _, _) => throw new Exception("Must not execute"),
            (report, _) => { reports.Add(report); return Task.CompletedTask; }, new(_database));
        var restored = Assert.Single(workers.ForOwner(_owner)); Assert.Empty(reports); Assert.Equal(status, restored.Status); Assert.Equal(before.Summary, restored.Summary);
        Assert.Equal(reported, restored.Reported); Assert.True(restored.Recovered);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => workers.RetryReportAsync(new("wrong-parent"), restored.Id, default));
        await workers.RetryReportAsync(_owner, restored.Id, default); Assert.Equal(reported ? 0 : 1, reports.Count);
        Assert.True(Assert.Single(workers.ForOwner(_owner)).Reported); Assert.True(Assert.Single(new CliWorkerStore(_database).Load()).Reported);
        Assert.Equal(1, workers.ClearFinished(_owner)); Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Real_worker_boundaries_are_persisted_and_restart_never_replays_a_successful_execution()
    {
        var calls = 0; var reports = new CliWorkerReports(_database);
        await using (var work = new CliHostedWork(default))
        await using (var workers = new CliWorkers(work, default, (_, _) => Task.CompletedTask,
            (_, _, _) => { calls++; return Task.FromResult<string?>("Durable outcome"); }, (report, token) => { reports.Enqueue(report, token); return Task.CompletedTask; }, _store))
        {
            var started = await workers.StartAsync(Parent, "Durable worker", "Do this once", default); await workers.WaitAsync(_owner, started.Id);
            var saved = Assert.Single(_store.Load()); Assert.Equal(CliWorkerStatus.Succeeded, saved.Status); Assert.True(saved.Reported);
        }
        using var reopened = new ConfigDatabase(Path.Combine(_folder, "configcli.db"));
        await using var restartedWork = new CliHostedWork(default);
        await using var restarted = new CliWorkers(restartedWork, default, (_, _) => throw new Exception("No seed replay"), (_, _, _) => throw new Exception("No execution replay"),
            (_, _) => throw new Exception("No delivery replay"), new(reopened));
        var restored = Assert.Single(restarted.ForOwner(_owner)); Assert.Equal(1, calls); Assert.True(restored.Reported);
        Assert.Single(reports.ForOwner(_owner)); Assert.Equal(1, restarted.ClearFinished(_owner)); Assert.Single(reports.ForOwner(_owner));
    }

    [Fact]
    public async Task Shutdown_retains_stopped_workers_for_manual_report_delivery_on_restart()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var work = new CliHostedWork(default);
        var workers = new CliWorkers(work, default, (_, _) => Task.CompletedTask,
            async (_, _, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return "unreachable"; },
            (_, _) => throw new Exception("Shutdown must not deliver"), _store);
        await workers.StartAsync(Parent, "Stop fixture", "Wait for shutdown", default); await entered.Task;
        await workers.DisposeAsync(); var restored = Assert.Single(new CliWorkerStore(_database).Load());
        Assert.Equal(CliWorkerStatus.Stopped, restored.Status); Assert.False(restored.Reported); Assert.True(restored.ReportRequired); Assert.Contains("explicit retry", restored.ReportError);
    }

    [Fact]
    public async Task Failed_seed_is_not_treated_as_an_executed_worker_or_a_missing_report()
    {
        await using var work = new CliHostedWork(default);
        await using var workers = new CliWorkers(work, default, (_, _) => throw new IOException("seed failed"), (_, _, _) => throw new Exception("No execution"), (_, _) => throw new Exception("No delivery"), _store);
        await Assert.ThrowsAsync<IOException>(() => workers.StartAsync(Parent, "Seed fixture", "Brief", default));
        var saved = Assert.Single(new CliWorkerStore(_database).Load()); Assert.Equal(CliWorkerStatus.Failed, saved.Status); Assert.False(saved.ReportRequired);
        Assert.Equal(1, workers.ClearFinished(_owner)); Assert.Empty(_store.Load());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("owner")]
    [InlineData("oversized")]
    public async Task Damaged_records_are_preserved_and_disable_new_admission_without_hiding_valid_workers(string damage)
    {
        var valid = Snapshot(CliWorkerStatus.Succeeded, true); _store.Save(valid, insert: true); var broken = Snapshot(CliWorkerStatus.Running); _store.Save(broken, insert: true);
        var change = damage == "json" ? "Snapshot='{'" : damage == "owner" ? "OwnerState='WRONG'" : "Snapshot=printf('%.*c',524289,'x')";
        _database.Execute("UPDATE CliWorkerJobs SET " + change + " WHERE Id=@id", new SqliteParameter("@id", broken.Id));
        var store = new CliWorkerStore(_database); await using var work = new CliHostedWork(default);
        await using var workers = new CliWorkers(work, default, (_, _) => throw new Exception("Must not seed"), (_, _, _) => throw new Exception("Must not execute"), (_, _) => Task.CompletedTask, store);
        Assert.NotNull(workers.PersistenceNotice); Assert.Equal(valid.Id, Assert.Single(workers.ForOwner(_owner)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workers.StartAsync(Parent, "Blocked", "Brief", default));
        Assert.Equal(2L, _database.Query("SELECT COUNT(*) AS Count FROM CliWorkerJobs").Single()["Count"]);
    }

    [Fact]
    public void Record_capacity_and_owner_checks_apply_before_overwriting_or_clearing_saved_records()
    {
        var row = Snapshot(CliWorkerStatus.Succeeded, true); _store.Save(row, insert: true);
        Assert.Throws<InvalidOperationException>(() => _store.Save(row with { Owner = new("other") }));
        Assert.Throws<InvalidOperationException>(() => _store.Remove(new("other"), [row.Id]));
        Assert.Equal(row.Owner, Assert.Single(_store.Load()).Owner);
        for (var i = 1; i < CliWorkers.MaximumRecords; i++) _store.Save(Snapshot(CliWorkerStatus.Succeeded, true), insert: true);
        Assert.Throws<InvalidOperationException>(() => _store.Save(Snapshot(CliWorkerStatus.Starting), insert: true)); Assert.Equal(256, _store.Load().Count);
    }

    [Fact]
    public async Task Persistence_failure_prevents_worker_execution_and_keeps_a_visible_failed_record()
    {
        var work = new CliHostedWork(default); var executed = false;
        await using var workers = new CliWorkers(work, default, (_, _) =>
        {
            _database.Execute("CREATE TRIGGER fail_worker_update BEFORE UPDATE ON CliWorkerJobs BEGIN SELECT RAISE(FAIL,'fixture locked'); END"); return Task.CompletedTask;
        }, (_, _, _) => { executed = true; return Task.FromResult<string?>("must not execute"); }, (_, _) => Task.CompletedTask, _store);
        var started = await workers.StartAsync(Parent, "Save failure", "Brief", default); await workers.WaitAsync(_owner, started.Id);
        Assert.False(executed); var visible = Assert.Single(workers.ForOwner(_owner)); Assert.Equal(CliWorkerStatus.Failed, visible.Status); Assert.Contains("persistence", visible.ReportError);
        _database.Execute("DROP TRIGGER fail_worker_update"); var recovered = Assert.Single(new CliWorkerStore(_database).Load()); Assert.Equal(CliWorkerStatus.Stopped, recovered.Status);
        // The owned work host deliberately reports the failed persistence lifetime at shutdown.
        await Assert.ThrowsAnyAsync<Exception>(() => work.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Human_review_without_delivery_survives_restart_and_cannot_be_retried_or_acknowledged_by_another_owner()
    {
        var record = Snapshot(CliWorkerStatus.Running); _store.Save(record, true);
        await using var work = new CliHostedWork(default);
        await using var workers = new CliWorkers(work, default, (_, _) => throw new Exception("No seed"), (_, _, _) => throw new Exception("No execution"), (_, _) => throw new Exception("No delivery"), new(_database));
        Assert.Throws<InvalidOperationException>(() => workers.AcknowledgeRecovered(new("other"), record.Id)); workers.AcknowledgeRecovered(_owner, record.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workers.RetryReportAsync(_owner, record.Id, default));
        var restored = Assert.Single(new CliWorkerStore(_database).Load()); Assert.True(restored.Reviewed); Assert.False(restored.Reported); Assert.Null(restored.ReportError);
        Assert.Equal(1, workers.ClearFinished(_owner, record.Id)); Assert.Empty(_store.Load());
    }

    [Fact]
    public void Retained_acknowledgement_checks_exact_owner_and_captured_delivery_state()
    {
        var record = Snapshot(CliWorkerStatus.Succeeded); var report = new CliWorkerReport(record.Id, record.Owner, record.StateId, record.Title, record.Status, "Summary", record.Directory, record.Provider, record.Model);
        var reports = new CliWorkerReports(_database); reports.Enqueue(report);
        Assert.Throws<InvalidOperationException>(() => reports.AcknowledgeRetained(new("other"), report.Id, CliWorkerReportStatus.Queued));
        reports.Defer(report); Assert.Throws<InvalidOperationException>(() => reports.AcknowledgeRetained(report.Owner, report.Id, CliWorkerReportStatus.Queued));
        Assert.NotNull(reports.ReadForOwner(report.Owner, report.Id)); reports.AcknowledgeRetained(report.Owner, report.Id, CliWorkerReportStatus.Deferred);
        Assert.Null(reports.ReadForOwner(report.Owner, report.Id)); reports.Enqueue(report); Assert.Equal(CliWorkerReportStatus.Reviewed, reports.FindReceipt(report.Owner, report.Id)!.Status);
    }

    [Fact]
    public void Aggregate_catalogue_capacity_is_enforced_from_actual_bytes_and_reopening_an_unchanged_catalogue_does_not_rewrite_it()
    {
        var accepted = 0;
        for (var i = 0; i < CliWorkers.MaximumRecords; i++)
        {
            var snapshot = Snapshot(CliWorkerStatus.Succeeded, true) with { Recovered = true, Brief = new string('b', 32768), Summary = new string('s', 16384), Directory = _folder + Path.DirectorySeparatorChar + new string('d', 30000) };
            try { _store.Save(snapshot, true); accepted++; }
            catch (IOException ex) { Assert.Contains("16 MiB", ex.Message); break; }
        }
        Assert.InRange(accepted, 1, CliWorkers.MaximumRecords - 1);
        var bytes = Convert.ToInt64(_database.Query("SELECT SUM(LENGTH(CAST(Snapshot AS BLOB))) AS Bytes FROM CliWorkerJobs").Single()["Bytes"]); Assert.InRange(bytes, 1, CliWorkerStore.MaximumRetainedBytes);
        _database.Execute("CREATE TRIGGER prevent_rewrite BEFORE UPDATE ON CliWorkerJobs BEGIN SELECT RAISE(FAIL,'unchanged records must not be rewritten'); END");
        var reopened = new CliWorkerStore(_database); Assert.Equal(accepted, reopened.Load().Count); Assert.Null(reopened.Notice);
    }

    [Fact]
    public void An_oversized_tampered_catalogue_is_not_materialized_or_silently_truncated()
    {
        var snapshot = Snapshot(CliWorkerStatus.Succeeded, true); _store.Save(snapshot, true);
        _database.Execute("UPDATE CliWorkerJobs SET Snapshot=printf('%.*c',16777217,'x'),PayloadBytes=1");
        var reopened = new CliWorkerStore(_database); Assert.Empty(reopened.Load()); Assert.Contains("16 MiB", reopened.Notice);
        Assert.Equal(1L, _database.Query("SELECT COUNT(*) AS Count FROM CliWorkerJobs").Single()["Count"]);
    }
}
