using System;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// Persistence rules the scheduler and UI rely on: whole-definition saves, skip, run history,
/// thread resolution and the cross-process run claim.
/// </summary>
public sealed class CalendarServiceManagementTests : IDisposable
{
    [Fact]
    public async Task Guarded_definition_save_refuses_stale_versions_and_run_claims_while_legacy_overload_is_retained()
    {
        var task = CalendarTestDatabase.DueDaily(); await _db.Calendar.CreateTaskAsync(task);
        var stamp = _db.Database.ExecuteScalar<string>("SELECT UpdatedAt FROM CalendarTasks WHERE Id=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", task.Id))!;
        var edit = (await _db.Calendar.GetTaskAsync(task.Id))!; edit.Title = "Must not replace";
        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "running", "test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.Calendar.SaveDefinitionAsync(edit, false, stamp));
        await _db.Calendar.ReleaseRunClaimAsync(task.Id, "running");
        await _db.Calendar.RecordTaskRunAsync(task.Id, "New runtime state");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.Calendar.SaveDefinitionAsync(edit, false, stamp));
        Assert.Equal("New runtime state", (await _db.Calendar.GetTaskAsync(task.Id))!.LastRunError);
        var fresh = (await _db.Calendar.GetTaskAsync(task.Id))!; fresh.Title = "Saved fresh";
        var current = _db.Database.ExecuteScalar<string>("SELECT UpdatedAt FROM CalendarTasks WHERE Id=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", task.Id))!;
        await _db.Calendar.SaveDefinitionAsync(fresh, false, current);
        Assert.Equal("Saved fresh", (await _db.Calendar.GetTaskAsync(task.Id))!.Title);
        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "late-run", "test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.Calendar.DeleteTaskAsync(task.Id, onlyIfIdle: true));
        Assert.NotNull(await _db.Calendar.GetTaskAsync(task.Id));
        await _db.Calendar.ReleaseRunClaimAsync(task.Id, "late-run");
        await _db.Calendar.DeleteTaskAsync(task.Id, onlyIfIdle: true);
        Assert.Null(await _db.Calendar.GetTaskAsync(task.Id));
    }

    private readonly CalendarTestDatabase _db = new();

    public void Dispose()
    {
        _db.Dispose();
    }

    [Fact]
    public async Task SaveDefinition_RoundTripsEveryFieldAndRecomputesNextRun()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);

        var loaded = await _db.Calendar.GetTaskAsync(task.Id);
        Assert.NotNull(loaded);
        loaded!.Title = "Renamed";
        loaded.DueTime = "10:30";
        loaded.Schedule.NotificationPolicy = "all";
        loaded.Schedule.WeekdaysOnly = true;
        loaded.StopCondition = "when the order ships";
        await _db.Calendar.SaveDefinitionAsync(loaded);

        var saved = await _db.Calendar.GetTaskAsync(task.Id);
        Assert.NotNull(saved);
        Assert.Equal("Renamed", saved!.Title);
        Assert.Equal("10:30", saved.DueTime);
        Assert.Equal("all", saved.Schedule.NotificationPolicy);
        Assert.True(saved.Schedule.WeekdaysOnly);
        Assert.Equal("when the order ships", saved.StopCondition);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, saved.Schedule.TargetSessionId);
        Assert.NotNull(saved.NextRunAt);
        Assert.Equal(10, saved.NextRunAt!.Value.Hour);
        Assert.Equal(30, saved.NextRunAt.Value.Minute);
        Assert.True(saved.NextRunAt > DateTime.UtcNow);
    }

    [Fact]
    public async Task SaveDefinition_WithoutReschedule_KeepsThePendingRun()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        var original = (await _db.Calendar.GetTaskAsync(task.Id))!.NextRunAt;

        var loaded = (await _db.Calendar.GetTaskAsync(task.Id))!;
        loaded.Title = "Cosmetic edit";
        await _db.Calendar.SaveDefinitionAsync(loaded, reschedule: false);

        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal("Cosmetic edit", saved.Title);
        Assert.Equal(original, saved.NextRunAt);
    }

    [Fact]
    public async Task SaveDefinition_RejectsAnInvalidDefinitionBeforeWriting()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        var loaded = (await _db.Calendar.GetTaskAsync(task.Id))!;
        loaded.Title = "";

        await Assert.ThrowsAsync<ArgumentException>(() => _db.Calendar.SaveDefinitionAsync(loaded));
        Assert.Equal("Daily task", (await _db.Calendar.GetTaskAsync(task.Id))!.Title);
    }

    [Fact]
    public async Task SkipNext_RecordsASkippedRunAndAdvances()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        var due = task.NextRunAt!.Value;

        await _db.Calendar.SkipNextAsync(task.Id);

        var runs = await _db.Calendar.ListRunsAsync(task.Id);
        var run = Assert.Single(runs);
        Assert.Equal("Skipped", run.Outcome);
        Assert.Equal(due, run.ScheduledAt);
        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Pending, saved.Status);
        Assert.True(saved.NextRunAt > due);
    }

    [Fact]
    public async Task SkipNext_OnTheLastOccurrence_CompletesTheTask()
    {
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);

        await _db.Calendar.SkipNextAsync(task.Id);

        Assert.Equal(CalendarTaskStatus.Completed, (await _db.Calendar.GetTaskAsync(task.Id))!.Status);
    }

    [Fact]
    public async Task TryClaimRun_OnlyOneClaimantWins()
    {
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);

        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "run-a", "PC:100"));
        Assert.False(await _db.Calendar.TryClaimRunAsync(task.Id, "run-b", "PC:200"));

        var claimed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.True(claimed.IsClaimed);
        Assert.Equal("run-a", claimed.ClaimedRunId);
        Assert.Equal("PC:100", claimed.ClaimedBy);

        // The wrong run id cannot release someone else's claim.
        await _db.Calendar.ReleaseRunClaimAsync(task.Id, "run-b");
        Assert.True((await _db.Calendar.GetTaskAsync(task.Id))!.IsClaimed);

        await _db.Calendar.ReleaseRunClaimAsync(task.Id, "run-a");
        Assert.False((await _db.Calendar.GetTaskAsync(task.Id))!.IsClaimed);
        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "run-b", "PC:200"));
    }

    [Fact]
    public async Task ReleaseDeadClaims_ClearsOnlyClaimsHeldByDeadLocalProcesses()
    {
        var dead = CalendarTestDatabase.DueOneOff("dead");
        var alive = CalendarTestDatabase.DueOneOff("alive");
        var remote = CalendarTestDatabase.DueOneOff("remote");
        await _db.Calendar.CreateTaskAsync(dead);
        await _db.Calendar.CreateTaskAsync(alive);
        await _db.Calendar.CreateTaskAsync(remote);
        await _db.Calendar.SaveRunAsync(new CalendarRun { Id = "run-dead", TaskId = dead.Id, ScheduledAt = DateTime.UtcNow });
        Assert.True(await _db.Calendar.TryClaimRunAsync(dead.Id, "run-dead", "PC:111"));
        Assert.True(await _db.Calendar.TryClaimRunAsync(alive.Id, "run-alive", "PC:222"));
        Assert.True(await _db.Calendar.TryClaimRunAsync(remote.Id, "run-remote", "OTHERPC:111"));

        var released = await _db.Calendar.ReleaseDeadClaimsAsync("PC", pid => pid == 222);

        Assert.Equal(1, released);
        Assert.False((await _db.Calendar.GetTaskAsync(dead.Id))!.IsClaimed);
        Assert.True((await _db.Calendar.GetTaskAsync(alive.Id))!.IsClaimed);
        Assert.True((await _db.Calendar.GetTaskAsync(remote.Id))!.IsClaimed);
        var deadRun = Assert.Single(await _db.Calendar.ListRunsAsync(dead.Id));
        Assert.Equal("Failed", deadRun.Outcome);
        Assert.NotNull(deadRun.FinishedAt);
    }

    [Fact]
    public async Task SaveRun_UpsertsOutcomeFields()
    {
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);
        var run = new CalendarRun { TaskId = task.Id, ScheduledAt = DateTime.UtcNow, SessionId = CalendarTestDatabase.ThreadStateId };
        await _db.Calendar.SaveRunAsync(run);

        run.Outcome = "Succeeded";
        run.Summary = "All good";
        run.MessageId = "assistant-1";
        run.FinishedAt = DateTime.UtcNow;
        await _db.Calendar.SaveRunAsync(run);

        var stored = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Succeeded", stored.Outcome);
        Assert.Equal("All good", stored.Summary);
        Assert.Equal("assistant-1", stored.MessageId);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, stored.SessionId);
        Assert.NotNull(stored.FinishedAt);
    }

    [Fact]
    public void ResolveStateId_AcceptsEitherTheStateIdOrTheSessionId()
    {
        Assert.Equal(CalendarTestDatabase.ThreadStateId, _db.Calendar.ResolveStateId(CalendarTestDatabase.ThreadStateId));
        Assert.Equal(CalendarTestDatabase.ThreadStateId, _db.Calendar.ResolveStateId(CalendarTestDatabase.ThreadSessionId));
        Assert.Null(_db.Calendar.ResolveStateId("nope"));
        Assert.Null(_db.Calendar.ResolveStateId(null));
    }

    [Fact]
    public async Task ListThreads_IncludesProjectThreadsAndTheWorkspaceChat()
    {
        var threads = await _db.Calendar.ListThreadsAsync();

        Assert.Contains(threads, t => t.StateId == CalendarTestDatabase.ThreadStateId && t.Label == "Demo / Main thread");
        Assert.Contains(threads, t => t.StateId == CalendarTestDatabase.WorkspaceStateId && t.Label == "Workspace chat");
    }

    [Fact]
    public async Task ListTasks_IncludesRecurringTasksThatStartedBeforeTheRange()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);

        var listed = await _db.Calendar.ListTasksAsync(DateTime.Today, DateTime.Today.AddDays(2), "pending", null);

        Assert.NotEmpty(listed);
        Assert.All(listed, t => Assert.Equal(task.Id, t.Id));
        Assert.True(listed.Count <= 3, "occurrence expansion must be bounded by the requested range");
    }

    [Fact]
    public async Task Delete_RemovesRunHistoryWithTheTask()
    {
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.SaveRunAsync(new CalendarRun { TaskId = task.Id, ScheduledAt = DateTime.UtcNow });

        await _db.Calendar.DeleteTaskAsync(task.Id);

        Assert.Null(await _db.Calendar.GetTaskAsync(task.Id));
        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task Resume_MovesTheNextRunPastEveryMissedOccurrence()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);

        // Paused three days ago, so three daily occurrences have gone by.
        await _db.Calendar.SetNextAsync(task.Id, DateTime.UtcNow.AddDays(-3));

        await _db.Calendar.ResumeAsync(task.Id);

        var resumed = await _db.Calendar.GetTaskAsync(task.Id);
        Assert.NotNull(resumed);
        Assert.Equal(CalendarTaskStatus.Pending, resumed!.Status);
        Assert.NotNull(resumed.NextRunAt);
        Assert.True(resumed.NextRunAt > DateTime.UtcNow.AddMinutes(-1),
            $"resume left the schedule in the past at {resumed.NextRunAt:O}, so the missed runs would all replay");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_PreservesAnUnrunFutureOneOffDeadline(bool movedDeadline)
    {
        var task = CalendarTestDatabase.DueOneOff();
        var expected = DateTime.UtcNow.Date.AddDays(2).AddHours(9).AddMinutes(30);
        task.DueDate = expected.Date; task.DueTime = "09:30"; task.Schedule.TimeZoneId = "UTC";
        task.NextRunAt = expected;
        await _db.Calendar.CreateTaskAsync(task);
        if (movedDeadline)
        {
            expected = expected.AddDays(1);
            await _db.Calendar.SetNextAsync(task.Id, expected);
        }
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
        await _db.Calendar.ResumeAsync(task.Id);
        var resumed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Pending, resumed.Status);
        Assert.Equal(expected, resumed.NextRunAt);
        Assert.Null(resumed.LastRunAt); Assert.Equal(0, resumed.RunCount);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("count")]
    [InlineData("watch-count")]
    [InlineData("watch-expired")]
    public async Task Resume_CompletesAnExhaustedSeriesWithoutCreatingAnotherPendingRun(string limit)
    {
        var task = CalendarTestDatabase.DueDaily();
        if (limit.EndsWith("expired")) task.EndDate = DateTime.UtcNow.Date.AddDays(-1);
        else task.EndAfter = 2;
        if (limit.StartsWith("watch-"))
        {
            task.IsWatch = true; task.IntervalMinutes = 60; task.Objective = "Check without exceeding the limit.";
        }
        await _db.Calendar.CreateTaskAsync(task);
        if (!limit.EndsWith("expired"))
        {
            await _db.Calendar.RecordTaskRunAsync(task.Id, null);
            await _db.Calendar.RecordTaskRunAsync(task.Id, null);
        }
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
        var before = (await _db.Calendar.GetTaskAsync(task.Id))!;

        await _db.Calendar.ResumeAsync(task.Id);

        var resumed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Completed, resumed.Status);
        Assert.Null(resumed.NextRunAt);
        Assert.Equal(before.RunCount, resumed.RunCount);
        Assert.Equal(before.LastRunAt, resumed.LastRunAt);
        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task Resume_MakesAnUnrunOverdueOneOffDueNow()
    {
        var task = CalendarTestDatabase.DueOneOff();
        task.DueDate = DateTime.UtcNow.Date.AddDays(-2); task.DueTime = "09:30"; task.Schedule.TimeZoneId = "UTC";
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
        var before = DateTime.UtcNow;
        await _db.Calendar.ResumeAsync(task.Id);
        var after = DateTime.UtcNow;
        var resumed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Pending, resumed.Status);
        Assert.InRange(resumed.NextRunAt!.Value, before, after);
    }

    [Fact]
    public async Task Resume_RetainsImmediateRetryForAPreviouslyRunOneOff()
    {
        var task = CalendarTestDatabase.DueOneOff();
        task.DueDate = DateTime.UtcNow.Date.AddDays(2); task.DueTime = "09:30"; task.Schedule.TimeZoneId = "UTC";
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.RecordTaskRunAsync(task.Id, "Failed manual run");
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
        var before = DateTime.UtcNow;
        await _db.Calendar.ResumeAsync(task.Id);
        var after = DateTime.UtcNow;
        var resumed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Pending, resumed.Status);
        Assert.InRange(resumed.NextRunAt!.Value, before, after);
        Assert.Equal(1, resumed.RunCount); Assert.NotNull(resumed.LastRunAt);
    }

    [Fact]
    public async Task Resume_RefusesAScheduleThatIsNotPaused()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);

        await Assert.ThrowsAsync<ArgumentException>(() => _db.Calendar.ResumeAsync(task.Id));
    }

    [Fact]
    public async Task Resume_RefusesAnUnknownTask()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _db.Calendar.ResumeAsync("no-such-task"));
    }

    [Fact]
    public async Task DeleteRun_RemovesARunThatNeverBecameOne()
    {
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        var run = new CalendarRun { TaskId = task.Id, ScheduledAt = DateTime.UtcNow };
        await _db.Calendar.SaveRunAsync(run);
        Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));

        await _db.Calendar.DeleteRunAsync(run.Id);

        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task DeleteRun_RefusesAnEmptyId()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _db.Calendar.DeleteRunAsync("  "));
    }
}
