using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

public sealed class CalendarOccurrenceCompletionTests : IDisposable
{
    private readonly CalendarTestDatabase _db = new();
    public void Dispose() => _db.Dispose();

    private static CalendarTask FutureDaily() => new()
    {
        Title = "Occurrence completion", Description = "Do the scheduled work.",
        TaskType = CalendarTaskType.Recurring, Recurrence = RecurrenceType.Daily,
        DueDate = new DateTime(2099, 1, 2), DueTime = "09:30",
        NextRunAt = new DateTime(2099, 1, 2, 9, 30, 0, DateTimeKind.Utc),
        SourceSessionId = CalendarTestDatabase.ThreadStateId,
        Schedule = new() { TargetSessionId = CalendarTestDatabase.ThreadStateId, TimeZoneId = "UTC" }
    };

    [Fact]
    public async Task FutureCompletionsPreserveEarlierRun_ThenSkipAdvancesPastAllCompletedDates()
    {
        var task = FutureDaily(); await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate.AddDays(1));
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate.AddDays(2));
        Assert.Equal(task.NextRunAt, (await _db.Calendar.GetTaskAsync(task.Id))!.NextRunAt);
        await _db.Calendar.SkipNextAsync(task.Id);
        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(task.NextRunAt!.Value.AddDays(3), saved.NextRunAt);
        Assert.Equal(CalendarTaskStatus.Pending, saved.Status);
        Assert.Equal("Skipped", Assert.Single(await _db.Calendar.ListRunsAsync(task.Id)).Outcome);
        Assert.Equal(0, saved.RunCount);
    }

    [Fact]
    public async Task CompletingMovedOccurrenceClearsOnlyConsumedOverrideAndKeepsOriginalCadence()
    {
        var task = FutureDaily(); task.RecurrenceInterval = 2;
        task.Schedule.NextOverrideUtc = task.NextRunAt!.Value.AddHours(2);
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate);
        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(task.NextRunAt.Value.AddDays(2), saved.NextRunAt);
        Assert.Null(saved.Schedule.NextOverrideUtc);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, saved.Schedule.TargetSessionId);
    }

    [Fact]
    public async Task CompletingFinalOccurrenceCompletesSeriesWithoutRecordingAnAssistantRun()
    {
        var task = FutureDaily(); task.EndDate = task.DueDate;
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate);
        var saved = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(CalendarTaskStatus.Completed, saved.Status);
        Assert.Null(saved.NextRunAt); Assert.NotNull(saved.CompletedAt);
        Assert.Empty(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal(0, saved.RunCount);
    }

    [Fact]
    public async Task ResumeAndDefinitionEditDoNotRestoreACompletedDate()
    {
        var task = FutureDaily(); await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate);
        await _db.Calendar.ResumeAsync(task.Id);
        var resumed = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(task.NextRunAt!.Value.AddDays(1), resumed.NextRunAt);
        resumed.DueTime = "10:30";
        await _db.Calendar.SaveDefinitionAsync(resumed);
        Assert.Equal(task.NextRunAt.Value.AddDays(1).AddHours(1), (await _db.Calendar.GetTaskAsync(task.Id))!.NextRunAt);
    }

    [Theory]
    [InlineData("2027-03-14", "02:30", "2027-03-15T06:30:00Z")]
    [InlineData("2027-11-07", "01:30", "2027-11-08T06:30:00Z")]
    public async Task CompletedDayAdvancesAcrossDaylightSavingBoundaries(string date, string time, string expected)
    {
        var task = FutureDaily(); task.DueDate = DateTime.Parse(date); task.DueTime = time;
        task.Schedule.TimeZoneId = "America/New_York";
        task.NextRunAt = CalendarSchedule.FirstRunUtc(task);
        await _db.Calendar.CreateTaskAsync(task);
        await _db.Calendar.CompleteTaskAsync(task.Id, task.DueDate);
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), (await _db.Calendar.GetTaskAsync(task.Id))!.NextRunAt);
    }
}
