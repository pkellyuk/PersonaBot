using Automaton.Cli.Services;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class WorkerReceiptRetentionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cli-worker-receipts-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly CliWorkerReports _queue;
    private static readonly CliWorkerOwner Parent = new("project/é-σ/chat", "project-one");
    public WorkerReceiptRetentionTests()
    { Directory.CreateDirectory(_folder); _database = new(Path.Combine(_folder, "configcli.db")); _queue = new(_database); }
    public void Dispose() { _database.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true); }
    private static CliWorkerReport Report(CliWorkerOwner? owner = null)
    {
        var id = Guid.NewGuid().ToString("N");
        return new(id, owner ?? Parent, "workers/" + id, "Fixture", CliWorkerStatus.Succeeded, "Saved result",
            Environment.CurrentDirectory, "fixture", "offline");
    }
    private CliWorkerReport Enqueue(CliWorkerReportStatus status, CliWorkerOwner? owner = null, CliWorkerReports? queue = null)
    {
        queue ??= _queue; var report = Report(owner); queue.Enqueue(report);
        if (status == CliWorkerReportStatus.Deferred) queue.Defer(report);
        else if (status != CliWorkerReportStatus.Queued)
        {
            var claim = queue.TryClaim(report.Owner, report.Id, _ => { })!;
            if (status != CliWorkerReportStatus.Processing) queue.Finish(claim, status == CliWorkerReportStatus.Completed);
            if (status == CliWorkerReportStatus.Reviewed) queue.AcknowledgeInterrupted(report.Owner, report.Id);
        }
        return report;
    }
    private long Count(string table) => _database.ExecuteScalar<long>("SELECT COUNT(*) FROM " + table);

    [Fact]
    public void Archiving_moves_only_payload_free_acknowledged_receipts_for_the_exact_parent()
    {
        var complete = Enqueue(CliWorkerReportStatus.Completed); var reviewed = Enqueue(CliWorkerReportStatus.Reviewed);
        var retained = new[] { CliWorkerReportStatus.Queued, CliWorkerReportStatus.Processing, CliWorkerReportStatus.Interrupted, CliWorkerReportStatus.Deferred }
            .Select(status => Enqueue(status)).ToArray();
        var other = Enqueue(CliWorkerReportStatus.Completed, new(Parent.StateId, "different-project"));
        Assert.Equal(0, _queue.ArchiveAcknowledged(new("chat", Parent.ProjectId)));
        Assert.Equal(2, _queue.ArchiveAcknowledged(new("PROJECT\\É-Σ\\CHAT", "PROJECT-ONE")));
        Assert.Equal(2, Count("CliWorkerReportReceipts")); Assert.Equal(5, Count("CliWorkerReports"));
        foreach (var report in retained) { Assert.NotNull(_queue.ReadForOwner(Parent, report.Id)); Assert.False(_queue.FindReceipt(Parent, report.Id)!.Archived); }
        Assert.False(_queue.FindReceipt(other.Owner, other.Id)!.Archived);
        Assert.Equal(CliWorkerReportStatus.Completed, _queue.FindReceipt(Parent, complete.Id)!.Status);
        Assert.Equal(CliWorkerReportStatus.Reviewed, _queue.FindReceipt(Parent, reviewed.Id)!.Status);
        Assert.Equal(0, _queue.ArchiveAcknowledged(Parent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Archived_receipt_survives_database_restart_and_keeps_delivery_idempotent(bool reviewed)
    {
        var status = reviewed ? CliWorkerReportStatus.Reviewed : CliWorkerReportStatus.Completed;
        var report = Enqueue(status); Assert.Equal(1, _queue.ArchiveAcknowledged(Parent));
        using var reopenedDatabase = new ConfigDatabase(_database.DatabasePath); var reopened = new CliWorkerReports(reopenedDatabase);
        reopened.Enqueue(report with { Owner = new("PROJECT\\É-Σ\\CHAT", "PROJECT-ONE") });
        Assert.Empty(reopened.ForOwner(Parent)); Assert.Null(reopened.Peek(Parent));
        Assert.Null(reopened.TryClaim(Parent, report.Id, _ => throw new Exception("Must not replay")));
        var receipt = reopened.FindReceipt(Parent, report.Id)!; Assert.True(receipt.Archived); Assert.Equal(status, receipt.Status);
        Assert.Null(reopened.FindReceipt(new(Parent.StateId, "wrong-project"), report.Id)); Assert.Null(reopened.FindReceipt(new("chat", Parent.ProjectId), report.Id));
        Assert.Throws<InvalidOperationException>(() => reopened.Enqueue(report with { Summary = "Different output" }));
        Assert.Throws<InvalidOperationException>(() => reopened.Enqueue(report with { Owner = new("another-parent") }));
        Assert.Equal(1, Count("CliWorkerReportReceipts")); Assert.Equal(0, Count("CliWorkerReports"));
    }

    [Fact]
    public void Full_live_queue_archives_acknowledged_receipts_before_admitting_a_new_report()
    {
        var queue = new CliWorkerReports(_database, maximumRecords: 2); var complete = Enqueue(CliWorkerReportStatus.Completed, queue: queue);
        var pending = Enqueue(CliWorkerReportStatus.Queued, queue: queue); var next = Report(); queue.Enqueue(next);
        Assert.True(queue.FindReceipt(Parent, complete.Id)!.Archived); Assert.Equal(2, queue.ForOwner(Parent).Count);
        Assert.Equal(pending.Id, queue.Peek(Parent)!.Id); queue.Enqueue(complete);
        Assert.Null(queue.TryClaim(Parent, complete.Id, _ => throw new Exception("Replay")));
        Assert.NotNull(queue.ReadForOwner(Parent, next.Id));
    }

    [Fact]
    public void Repeated_completed_work_does_not_exhaust_live_slots_and_archive_reads_stay_paged()
    {
        var queue = new CliWorkerReports(_database, maximumRecords: 1);
        var ids = new List<string>();
        for (var i = 0; i < 121; i++) ids.Add(Enqueue(CliWorkerReportStatus.Completed, queue: queue).Id);
        Assert.Equal(1, Count("CliWorkerReports")); Assert.Equal(120, Count("CliWorkerReportReceipts"));
        var first = queue.ArchivedForOwner(Parent); var second = queue.ArchivedForOwner(Parent, 50); var last = queue.ArchivedForOwner(Parent, 100);
        Assert.Equal(50, first.Items.Count); Assert.True(first.HasMore); Assert.Equal(50, second.Items.Count); Assert.True(second.HasMore);
        Assert.Equal(20, last.Items.Count); Assert.False(last.HasMore);
        Assert.Equal(ids.Take(120), first.Items.Concat(second.Items).Concat(last.Items).Select(item => item.Id));
        Assert.Empty(queue.ArchivedForOwner(new(Parent.StateId, "other-project")).Items);
    }

    [Theory]
    [InlineData(-1, 50)]
    [InlineData(0, 0)]
    [InlineData(0, 101)]
    public void Archive_page_rejects_invalid_bounds(int offset, int limit)
        => Assert.Throws<ArgumentOutOfRangeException>(() => _queue.ArchivedForOwner(Parent, offset, limit));

    [Theory]
    [InlineData(null)]
    [InlineData("project-one")]
    public void Archive_page_uses_owner_and_order_index_without_a_temporary_sort(string? project)
    {
        var owner = new CliWorkerOwner(Parent.StateId, project); Enqueue(CliWorkerReportStatus.Completed, owner); _queue.ArchiveAcknowledged(owner);
        var plan = _database.Query("""
            EXPLAIN QUERY PLAN SELECT Id,StateId,ProjectId,Status FROM CliWorkerReportReceipts
            WHERE StateId=@state AND COALESCE(ProjectId,'')=@project ORDER BY CreatedAt,Id LIMIT @limit OFFSET @offset
            """, new SqliteParameter("@state", owner.StateId.ToUpperInvariant()), new SqliteParameter("@project", project?.ToUpperInvariant() ?? ""),
            new SqliteParameter("@limit", 51), new SqliteParameter("@offset", (object)0));
        var details = string.Join("\n", plan.Select(row => row["detail"]));
        Assert.Contains("USING INDEX", details); Assert.DoesNotContain("TEMP B-TREE", details);
        Assert.Single(_queue.ArchivedForOwner(owner).Items);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("bytes")]
    public void Failed_admission_rolls_back_automatic_archival_as_well_as_the_new_report(string limit)
    {
        var queue = new CliWorkerReports(_database, maximumRecords: 2, maximumPending: limit == "pending" ? 1 : 10,
            maximumBytes: limit == "bytes" ? 1024 : 100000);
        var complete = Enqueue(CliWorkerReportStatus.Completed, queue: queue); var pending = Enqueue(CliWorkerReportStatus.Queued, queue: queue);
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(Report() with { Summary = new string('x', 1000) }));
        Assert.Equal(0, Count("CliWorkerReportReceipts")); Assert.Equal(2, Count("CliWorkerReports"));
        Assert.False(queue.FindReceipt(Parent, complete.Id)!.Archived); Assert.Equal(pending.Id, queue.Peek(Parent)!.Id);
    }

    [Fact]
    public void Archive_failure_rolls_back_all_copies_and_deletions()
    {
        var first = Enqueue(CliWorkerReportStatus.Completed); var second = Enqueue(CliWorkerReportStatus.Reviewed);
        _database.Execute("CREATE TRIGGER FailReceiptArchive BEFORE INSERT ON CliWorkerReportReceipts WHEN NEW.Status=5 BEGIN SELECT RAISE(ABORT,'Fixture archive write failure'); END");
        Assert.Throws<SqliteException>(() => _queue.ArchiveAcknowledged(Parent));
        Assert.Equal(0, Count("CliWorkerReportReceipts")); Assert.Equal(2, Count("CliWorkerReports"));
        _database.Execute("DROP TRIGGER FailReceiptArchive"); Assert.Equal(2, _queue.ArchiveAcknowledged(Parent));
        _queue.Enqueue(first); _queue.Enqueue(second); Assert.Empty(_queue.PendingOwners());
    }

    [Fact]
    public void Cancelled_archival_and_corrupt_completed_metadata_preserve_the_live_records()
    {
        var report = Enqueue(CliWorkerReportStatus.Completed); using var stop = new CancellationTokenSource(); stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _queue.ArchiveAcknowledged(Parent, stop.Token));
        _database.Execute("UPDATE CliWorkerReports SET PayloadHash='invalid' WHERE Id=@id", new SqliteParameter("@id", report.Id));
        Assert.Throws<SqliteException>(() => _queue.ArchiveAcknowledged(Parent));
        Assert.Equal(1, Count("CliWorkerReports")); Assert.Equal(0, Count("CliWorkerReportReceipts"));
    }

    [Fact]
    public void A_completed_status_with_a_retained_payload_is_not_eligible_for_archival()
    {
        var report = Enqueue(CliWorkerReportStatus.Queued);
        _database.Execute("UPDATE CliWorkerReports SET Status=2 WHERE Id=@id", new SqliteParameter("@id", report.Id));
        Assert.Equal(0, _queue.ArchiveAcknowledged(Parent)); Assert.NotNull(_queue.ReadForOwner(Parent, report.Id));
        Assert.False(_queue.FindReceipt(Parent, report.Id)!.Archived); Assert.Equal(0, Count("CliWorkerReportReceipts"));
    }

    [Fact]
    public void Concurrent_archival_and_duplicate_delivery_across_queue_instances_never_create_a_new_claim()
    {
        var reports = Enumerable.Range(0, 24).Select(_ => Enqueue(CliWorkerReportStatus.Completed)).ToArray();
        var other = new CliWorkerReports(_database);
        Parallel.For(0, 100, index => { var queue = index % 2 == 0 ? _queue : other; if (index % 3 == 0) queue.ArchiveAcknowledged(Parent); else queue.Enqueue(reports[index % reports.Length]); });
        Assert.Equal(24, Count("CliWorkerReportReceipts")); Assert.Equal(0, Count("CliWorkerReports"));
        Assert.Empty(_queue.PendingOwners()); Assert.All(reports, report => Assert.True(other.FindReceipt(Parent, report.Id)!.Archived));
    }
}
