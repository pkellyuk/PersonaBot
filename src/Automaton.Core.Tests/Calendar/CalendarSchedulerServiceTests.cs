using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// End-to-end scheduler behaviour against an isolated database with a fake turn runner: what
/// runs, where, what gets recorded, how the schedule advances, and what reaches the inbox.
/// </summary>
public sealed class CalendarSchedulerServiceTests : IDisposable
{
    private readonly CalendarTestDatabase _db = new();
    private readonly FakeConversationRunner _runner = new();

    public void Dispose()
    {
        _db.Dispose();
    }

    private CalendarSchedulerService NewScheduler()
    {
        return new CalendarSchedulerService(_db.Calendar, _runner, _db.Inbox);
    }

    private static async Task WaitForIdleAsync(CalendarSchedulerService scheduler, string taskId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (scheduler.IsTaskRunning(taskId))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), "run did not finish");
            await Task.Delay(25);
        }
    }

    private async Task<CalendarTask> RunOnceAsync(CalendarSchedulerService scheduler, CalendarTask task)
    {
        await _db.Calendar.CreateTaskAsync(task);
        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);
        return (await _db.Calendar.GetTaskAsync(task.Id))!;
    }

    [Fact]
    public async Task DueOneOff_RunsInTheTargetChatAndCompletes()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();

        var after = await RunOnceAsync(scheduler, task);

        var call = Assert.Single(_runner.Calls);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, call.StateId);
        Assert.Equal(task.Id, call.CalendarTaskId);
        Assert.Contains("Do the thing.", call.Prompt);
        Assert.Contains(task.Id, call.Prompt);

        Assert.Equal(CalendarTaskStatus.Completed, after.Status);
        Assert.Equal(1, after.RunCount);
        Assert.NotNull(after.LastRunAt);
        Assert.Null(after.LastRunError);
        Assert.Null(after.NextRunAt);
        Assert.False(after.IsClaimed);

        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Succeeded", run.Outcome);
        Assert.Equal("Done.", run.Summary);
        Assert.Equal("assistant-1", run.MessageId);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, run.SessionId);
        Assert.NotNull(run.FinishedAt);
        Assert.Empty(await _db.Inbox.ListAsync());
    }

    [Theory]
    [InlineData("UTC", false)]
    [InlineData("Pacific/Kiritimati", false)]
    [InlineData("America/Los_Angeles", false)]
    [InlineData("UTC", true)]
    [InlineData("Pacific/Kiritimati", true)]
    [InlineData("America/Los_Angeles", true)]
    public async Task HumanCompletedRecurringOccurrence_IsNotExecutedByScheduler(string zoneId, bool legacyPointer)
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        var due = task.NextRunAt!.Value;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(due, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zoneId));
        task.Schedule.TimeZoneId = zoneId;
        task.DueDate = local.Date.AddDays(-3);
        task.DueTime = local.ToString("HH:mm");
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.CompleteTaskAsync(task.Id, local.Date);
        if (legacyPointer) await _db.Calendar.SetNextAsync(task.Id, due);

        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);

        Assert.Empty(_runner.Calls);
        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Pending, saved.Status);
        Assert.True(saved.NextRunAt > due);
        Assert.Equal(0, saved.RunCount);
        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal(local.Date, Assert.Single(await _db.Calendar.GetOccurrencesAsync(task.Id)).OccurrenceDate);
    }

    [Fact]
    public async Task ConsumedRecurringOverrideDoesNotRunAgainAtTheSameMovedTime()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        task.Schedule.NextOverrideUtc = task.NextRunAt;
        await RunOnceAsync(scheduler, task);
        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);
        Assert.Single(_runner.Calls);
        Assert.Null((await _db.Calendar.GetTaskAsync(task.Id))!.Schedule.NextOverrideUtc);
    }

    [Fact]
    public async Task DueRecurring_AdvancesToTheNextOccurrenceAndStaysPending()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        var due = task.NextRunAt!.Value;

        var after = await RunOnceAsync(scheduler, task);

        Assert.Single(_runner.Calls);
        Assert.Equal(CalendarTaskStatus.Pending, after.Status);
        Assert.Equal(1, after.RunCount);
        Assert.NotNull(after.NextRunAt);
        Assert.True(after.NextRunAt > DateTime.UtcNow);
        Assert.Equal(due.Hour, after.NextRunAt!.Value.Hour);
        Assert.Equal(due.Minute, after.NextRunAt.Value.Minute);

        // A second poll must not run it again.
        await scheduler.PollOnceAsync(CancellationToken.None);
        Assert.Single(_runner.Calls);
    }

    [Fact]
    public async Task NotDue_DoesNotRun()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        task.NextRunAt = DateTime.UtcNow.AddHours(1);

        await RunOnceAsync(scheduler, task);

        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task Failure_PausesTheScheduleAndAlertsTheInbox()
    {
        _runner.OnTurn = (_, _, _) => throw new InvalidOperationException("Model unavailable");
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();

        var after = await RunOnceAsync(scheduler, task);

        Assert.Equal(CalendarTaskStatus.Paused, after.Status);
        Assert.Equal("Model unavailable", after.LastRunError);
        Assert.Equal(1, after.RunCount);
        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Failed", run.Outcome);
        var alert = Assert.Single(await _db.Inbox.ListAsync());
        Assert.Equal(task.Id, alert.SourceTaskId);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, alert.SourceSessionId);
        Assert.Contains("Failed", alert.Title);
        Assert.Equal("Model unavailable", alert.Message);
    }

    [Fact]
    public async Task PermissionRequest_IsGranted_AndTheRunCarriesOn()
    {
        // Scheduled runs are granted what they ask for (19 Oct 2026); they used to stop as Needs input.
        _runner.OnTurn = async (_, askPermission, _) =>
        {
            await askPermission!(new PermissionRequest { Permission = "bash" });
            return "Ran the command.";
        };
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();

        var after = await RunOnceAsync(scheduler, task);

        Assert.NotEqual(CalendarTaskStatus.Paused, after.Status);
        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Succeeded", run.Outcome);
        Assert.Equal("Ran the command.", run.Summary);
    }

    [Fact]
    public async Task NotifyAll_PostsSuccessesToTheInbox()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        task.Schedule.NotificationPolicy = "all";

        await RunOnceAsync(scheduler, task);

        var alert = Assert.Single(await _db.Inbox.ListAsync());
        Assert.Contains("Succeeded", alert.Title);
        Assert.Equal("Done.", alert.Message);
    }

    [Fact]
    public async Task EndAfter_CompletesOnTheFinalRun()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        task.EndAfter = 1;

        var after = await RunOnceAsync(scheduler, task);

        Assert.Equal(CalendarTaskStatus.Completed, after.Status);
        Assert.Null(after.NextRunAt);
    }

    [Fact]
    public async Task SkipPolicy_SkipsAnOldMissedRunWithoutExecuting()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        task.Schedule.MissedRunPolicy = "skip";
        task.NextRunAt = DateTime.UtcNow.AddMinutes(-30);

        var after = await RunOnceAsync(scheduler, task);

        Assert.Empty(_runner.Calls);
        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Skipped", run.Outcome);
        Assert.Equal(CalendarTaskStatus.Pending, after.Status);
        Assert.True(after.NextRunAt > DateTime.UtcNow);
    }

    [Fact]
    public async Task SkipPolicy_StillRunsARecentlyMissedRun()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        task.Schedule.MissedRunPolicy = "skip";

        await RunOnceAsync(scheduler, task);

        Assert.Single(_runner.Calls);
    }

    [Fact]
    public async Task ClaimHeldByAnotherProcess_IsLeftAlone()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);
        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "elsewhere", "OTHERPC:1"));

        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);

        Assert.Empty(_runner.Calls);
        Assert.False(await scheduler.RunNowAsync(task.Id));
        Assert.Equal("elsewhere", (await _db.Calendar.GetTaskAsync(task.Id))!.ClaimedRunId);
    }

    [Fact]
    public async Task ClaimHeldByADeadLocalProcess_IsRecoveredAndTheTaskRuns()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.SaveRunAsync(new CalendarRun { Id = "stale", TaskId = task.Id, ScheduledAt = DateTime.UtcNow });
        // Pid 1 is never a user process on Windows; on Linux it is init, which would count as alive.
        var deadPid = OperatingSystem.IsWindows() ? 1 : int.MaxValue - 7;
        Assert.True(await _db.Calendar.TryClaimRunAsync(task.Id, "stale", $"{Environment.MachineName}:{deadPid}"));

        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);

        Assert.Single(_runner.Calls);
        var runs = await _db.Calendar.ListRunsAsync(task.Id);
        Assert.Contains(runs, r => r.Id == "stale" && r.Outcome == "Failed");
        Assert.Contains(runs, r => r.Outcome == "Succeeded");
    }

    [Fact]
    public async Task TwoSchedulersOnTheSameDatabase_RunATaskOnce()
    {
        var gate = new TaskCompletionSource();
        _runner.OnTurn = async (_, _, _) =>
        {
            await gate.Task;
            return "Done.";
        };
        var first = NewScheduler();
        var second = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);

        await Task.WhenAll(first.PollOnceAsync(CancellationToken.None), second.PollOnceAsync(CancellationToken.None));
        Assert.True(first.IsTaskRunning(task.Id) ^ second.IsTaskRunning(task.Id), "exactly one scheduler should own the run");
        gate.SetResult();
        await WaitForIdleAsync(first, task.Id);
        await WaitForIdleAsync(second, task.Id);

        Assert.Single(_runner.Calls);
        Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task LlmCompletesTheTaskDuringTheRun_IsNotRescheduled()
    {
        _runner.OnTurn = async (call, _, _) =>
        {
            await _db.Calendar.SetStatusAsync(call.CalendarTaskId!, CalendarTaskStatus.Completed);
            return "Stop condition met.";
        };
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();

        var after = await RunOnceAsync(scheduler, task);

        Assert.Equal(CalendarTaskStatus.Completed, after.Status);
        Assert.Equal(1, after.RunCount);
        Assert.Equal("Succeeded", Assert.Single(await _db.Calendar.ListRunsAsync(task.Id)).Outcome);
    }

    [Fact]
    public async Task LlmDeletesTheTaskDuringTheRun_DoesNotThrowOrResurrectIt()
    {
        _runner.OnTurn = async (call, _, _) =>
        {
            await _db.Calendar.DeleteTaskAsync(call.CalendarTaskId!);
            return "Deleted.";
        };
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        await _db.Calendar.CreateTaskAsync(task);

        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, task.Id);

        Assert.Null(await _db.Calendar.GetTaskAsync(task.Id));
        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
    }

    [Fact]
    public async Task MissingTargetChat_NeedsInputAndPauses()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        task.SourceSessionId = "gone";
        task.Schedule.TargetSessionId = null;

        var after = await RunOnceAsync(scheduler, task);

        Assert.Empty(_runner.Calls);
        Assert.Equal(CalendarTaskStatus.Paused, after.Status);
        Assert.Equal("Needs input", Assert.Single(await _db.Calendar.ListRunsAsync(task.Id)).Outcome);
    }

    [Fact]
    public async Task LegacyTaskWithoutATarget_FallsBackToItsOldExecutionSession()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueOneOff();
        task.SourceSessionId = "session-that-no-longer-exists";
        task.Schedule.TargetSessionId = null;
        task.TaskSessionId = CalendarTestDatabase.WorkspaceStateId;

        await RunOnceAsync(scheduler, task);

        Assert.Equal(CalendarTestDatabase.WorkspaceStateId, Assert.Single(_runner.Calls).StateId);
    }

    [Fact]
    public async Task StopRun_MarksTheRunStoppedAndPauses()
    {
        _runner.OnTurn = async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return "unreachable";
        };
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        await _db.Calendar.CreateTaskAsync(task);
        await scheduler.PollOnceAsync(CancellationToken.None);
        Assert.True(scheduler.IsTaskRunning(task.Id));

        scheduler.StopRun(task.Id);
        await WaitForIdleAsync(scheduler, task.Id);

        var after = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Paused, after.Status);
        Assert.Equal("Stopped", Assert.Single(await _db.Calendar.ListRunsAsync(task.Id)).Outcome);
        Assert.False(after.IsClaimed);
    }

    [Fact]
    public async Task RunNow_RunsAnUnscheduledTaskImmediately()
    {
        var scheduler = NewScheduler();
        var task = CalendarTestDatabase.DueDaily();
        task.NextRunAt = DateTime.UtcNow.AddDays(1);
        await _db.Calendar.CreateTaskAsync(task);

        Assert.True(await scheduler.RunNowAsync(task.Id));
        await WaitForIdleAsync(scheduler, task.Id);

        Assert.Single(_runner.Calls);
        Assert.Equal(1, (await _db.Calendar.GetTaskAsync(task.Id))!.RunCount);
    }

    [Fact]
    public void WithoutARunner_TheSchedulerIsUnavailable()
    {
        var scheduler = new CalendarSchedulerService(_db.Calendar, null, _db.Inbox);

        Assert.False(scheduler.IsAvailable);
        scheduler.Start();
        Assert.False(scheduler.IsRunning);
    }

    [Fact]
    public async Task TwoTasksInOneChat_TheSecondIsDeferredRatherThanRunOrFailed()
    {
        var scheduler = NewScheduler();
        var gate = new TaskCompletionSource();
        _runner.OnTurn = async (_, _, _) =>
        {
            await gate.Task;
            return "Done.";
        };

        // Both fall due now and both target the seeded thread.
        var first = CalendarTestDatabase.DueDaily("First");
        var second = CalendarTestDatabase.DueDaily("Second");
        await _db.Calendar.CreateTaskAsync(first);
        await _db.Calendar.CreateTaskAsync(second);
        var secondNextBefore = (await _db.Calendar.GetTaskAsync(second.Id))!.NextRunAt;

        await scheduler.PollOnceAsync(CancellationToken.None);

        // One turn is in flight; wait for the other to have been turned away.
        var stopwatch = Stopwatch.StartNew();
        while (scheduler.IsTaskRunning(first.Id) && scheduler.IsTaskRunning(second.Id))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), "neither run was deferred");
            await Task.Delay(25);
        }

        var running = Assert.Single(_runner.Calls);
        var deferredId = running.CalendarTaskId == first.Id ? second.Id : first.Id;
        await WaitForIdleAsync(scheduler, deferredId);

        // Deferred means: no run row at all, and the schedule exactly where it was.
        Assert.Empty(await _db.Calendar.ListRunsAsync(deferredId));
        var deferred = (await _db.Calendar.GetTaskAsync(deferredId))!;
        Assert.Equal(CalendarTaskStatus.Pending, deferred.Status);
        if (deferredId == second.Id)
        {
            Assert.Equal(secondNextBefore, deferred.NextRunAt);
        }

        gate.SetResult();
        await WaitForIdleAsync(scheduler, running.CalendarTaskId!);

        // And once the chat is free the deferred task runs on the next poll.
        await scheduler.PollOnceAsync(CancellationToken.None);
        await WaitForIdleAsync(scheduler, deferredId);
        Assert.Contains(_runner.Calls, c => c.CalendarTaskId == deferredId);
    }
}
