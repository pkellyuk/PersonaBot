using System;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// The browser's form and the desktop's editor become the same task. These pin the translation.
/// </summary>
public sealed class CalendarTaskDraftTests
{
    private static CalendarTaskDraft Repeating() => new()
    {
        Title = "Morning check",
        Instructions = "Look at overnight orders.",
        Kind = "repeating",
        DueDate = "2026-09-07",
        DueTime = "09:00",
        TimeZoneId = "UTC",
        Recurrence = "Daily",
        Interval = 1,
        WeekdaysOnly = true,
        EndMode = "count",
        EndCount = 10,
        Notify = "all",
        Missed = "skip",
    };

    [Fact]
    public void ARepeatingDraft_BecomesARecurringTask()
    {
        var task = new CalendarTask();

        Repeating().ApplyTo(task);

        Assert.Equal("Morning check", task.Title);
        Assert.Equal("Look at overnight orders.", task.Description);
        Assert.False(task.IsWatch);
        Assert.Null(task.Objective);
        Assert.Equal(CalendarTaskType.Recurring, task.TaskType);
        Assert.Equal(RecurrenceType.Daily, task.Recurrence);
        Assert.Equal(1, task.RecurrenceInterval);
        Assert.Null(task.IntervalMinutes);
        Assert.Equal(new DateTime(2026, 9, 7), task.DueDate);
        Assert.Equal("09:00", task.DueTime);
        Assert.True(task.Schedule.WeekdaysOnly);
        Assert.Equal(10, task.EndAfter);
        Assert.Null(task.EndDate);
        Assert.Equal("all", task.Schedule.NotificationPolicy);
        Assert.Equal("skip", task.Schedule.MissedRunPolicy);
        Assert.Equal("UTC", task.Schedule.TimeZoneId);
    }

    [Fact]
    public void ACheckDraft_BecomesAWatchWithAnObjectiveAndMinutes()
    {
        var task = new CalendarTask();

        new CalendarTaskDraft
        {
            Title = "Order 88213",
            Instructions = "Has it shipped?",
            Kind = "check",
            Interval = 30,
            StopCondition = "It has shipped",
            Baseline = "In warehouse",
            TimeZoneId = "UTC",
        }.ApplyTo(task);

        Assert.True(task.IsWatch);
        Assert.Equal("Has it shipped?", task.Objective);
        Assert.Equal(30, task.IntervalMinutes);
        Assert.Equal(CalendarTaskType.Recurring, task.TaskType);
        Assert.Null(task.Recurrence);
        Assert.Equal("It has shipped", task.StopCondition);
        Assert.Equal("In warehouse", task.LastObservation);
    }

    [Fact]
    public void WeekdaysOnly_IsDroppedUnlessTheTaskRepeatsDaily()
    {
        var task = new CalendarTask();
        var draft = Repeating();
        draft.Recurrence = "Weekly";

        draft.ApplyTo(task);

        Assert.False(task.Schedule.WeekdaysOnly);
    }

    [Fact]
    public void EndingNever_ClearsBothEndConstraints()
    {
        var task = new CalendarTask { EndAfter = 5, EndDate = new DateTime(2027, 1, 1) };
        var draft = Repeating();
        draft.EndMode = "never";

        draft.ApplyTo(task);

        Assert.Null(task.EndAfter);
        Assert.Null(task.EndDate);
    }

    [Fact]
    public void EditingKeepsWhatTheFormDidNotSend()
    {
        var task = new CalendarTask
        {
            Title = "Keep me",
            Description = "Keep this too",
            TaskType = CalendarTaskType.Recurring,
            Recurrence = RecurrenceType.Weekly,
            RecurrenceInterval = 2,
            DueDate = new DateTime(2026, 9, 1),
            DueTime = "08:30",
            Schedule = new CalendarScheduleOptions { TimeZoneId = "UTC", NotificationPolicy = "failures" },
        };

        new CalendarTaskDraft { DueTime = "10:15" }.ApplyTo(task);

        Assert.Equal("Keep me", task.Title);
        Assert.Equal("Keep this too", task.Description);
        Assert.Equal(RecurrenceType.Weekly, task.Recurrence);
        Assert.Equal(2, task.RecurrenceInterval);
        Assert.Equal("10:15", task.DueTime);
        Assert.Equal("failures", task.Schedule.NotificationPolicy);
    }

    [Theory]
    [InlineData("kind", "sometimes")]
    [InlineData("recurrence", "Fortnightly")]
    [InlineData("endMode", "eventually")]
    [InlineData("notify", "loudly")]
    [InlineData("missed", "ignore")]
    [InlineData("dueDate", "07/09/2026")]
    [InlineData("dueTime", "9am")]
    public void ABadValue_IsRefusedWithAMessage(string field, string value)
    {
        var draft = Repeating();
        switch (field)
        {
            case "kind": draft.Kind = value; break;
            case "recurrence": draft.Recurrence = value; break;
            case "endMode": draft.EndMode = value; break;
            case "notify": draft.Notify = value; break;
            case "missed": draft.Missed = value; break;
            case "dueDate": draft.DueDate = value; break;
            case "dueTime": draft.DueTime = value; break;
        }

        var ex = Assert.Throws<ArgumentException>(() => draft.ApplyTo(new CalendarTask()));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void Preview_NamesTheScheduleAndTheNextRuns()
    {
        var task = new CalendarTask { Schedule = new CalendarScheduleOptions { TargetSessionId = "preview" } };
        var draft = Repeating();
        draft.WeekdaysOnly = false;
        draft.ApplyTo(task);

        var preview = CalendarTaskDraft.Preview(task, new DateTime(2026, 9, 6, 12, 0, 0, DateTimeKind.Utc));

        Assert.Contains("Every 1 Daily at 09:00", preview.Summary);
        Assert.Equal(3, preview.NextRuns.Count);
        Assert.Equal("Mon 07 Sep 09:00", preview.NextRuns[0]);
        Assert.Equal("Tue 08 Sep 09:00", preview.NextRuns[1]);
        Assert.Null(preview.Note);
    }

    [Fact]
    public void Preview_RefusesADraftThatCannotRun()
    {
        var task = new CalendarTask { Schedule = new CalendarScheduleOptions { TargetSessionId = "preview" } };
        new CalendarTaskDraft { Title = "No instructions", Kind = "once", DueDate = "2026-09-07", DueTime = "09:00", TimeZoneId = "UTC" }.ApplyTo(task);

        var ex = Assert.Throws<ArgumentException>(() => CalendarTaskDraft.Preview(task, DateTime.UtcNow));
        Assert.Contains("instructions", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
