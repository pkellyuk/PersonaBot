using System;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// The next-run maths shared by the tool, scheduler and UI. The important property is that a
/// recurring task advances along its original wall-clock series: a 09:00 task that ran late at
/// 09:40 is still due at 09:00 tomorrow, not 09:40.
/// </summary>
public sealed class CalendarScheduleTests
{
    private static CalendarTask Daily(string time = "09:00", string zone = "UTC")
    {
        return new CalendarTask
        {
            Title = "Daily",
            Description = "Do it",
            TaskType = CalendarTaskType.Recurring,
            Recurrence = RecurrenceType.Daily,
            DueDate = new DateTime(2026, 9, 1),
            DueTime = time,
            Schedule = new CalendarScheduleOptions { TimeZoneId = zone }
        };
    }

    [Fact]
    public void NextAfter_AdvancesFromTheWallClockSeries_NotFromTheRunTime()
    {
        var task = Daily();
        var lateRun = new DateTime(2026, 9, 3, 9, 40, 0, DateTimeKind.Utc);

        var next = CalendarSchedule.NextAfter(task, lateRun);

        Assert.Equal(new DateTime(2026, 9, 4, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextAfter_HonoursRecurrenceInterval()
    {
        var task = Daily();
        task.RecurrenceInterval = 3;

        var next = CalendarSchedule.NextAfter(task, new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc));

        Assert.Equal(new DateTime(2026, 9, 4, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextAfter_WeekdaysOnly_SkipsTheWeekend()
    {
        var task = Daily();
        task.Schedule.WeekdaysOnly = true;
        var friday = new DateTime(2026, 9, 4, 9, 0, 0, DateTimeKind.Utc);

        var next = CalendarSchedule.NextAfter(task, friday);

        Assert.Equal(new DateTime(2026, 9, 7, 9, 0, 0, DateTimeKind.Utc), next);
        Assert.Equal(DayOfWeek.Monday, next!.Value.DayOfWeek);
    }

    [Fact]
    public void NextAfter_StopsAtEndDate()
    {
        var task = Daily();
        task.EndDate = new DateTime(2026, 9, 3);

        Assert.NotNull(CalendarSchedule.NextAfter(task, new DateTime(2026, 9, 2, 9, 0, 0, DateTimeKind.Utc)));
        Assert.Null(CalendarSchedule.NextAfter(task, new DateTime(2026, 9, 3, 9, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void NextAfter_Monthly_ClampsShortMonthsWithoutThrowing()
    {
        var task = Daily();
        task.Recurrence = RecurrenceType.Monthly;
        task.DueDate = new DateTime(2026, 1, 31);

        var next = CalendarSchedule.NextAfter(task, new DateTime(2026, 1, 31, 9, 0, 0, DateTimeKind.Utc));

        Assert.Equal(new DateTime(2026, 2, 28, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextAfter_Watch_StepsFromTheGivenInstant()
    {
        var task = new CalendarTask { Title = "Watch", Objective = "Check", IsWatch = true, IntervalMinutes = 30 };
        var after = new DateTime(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(after.AddMinutes(30), CalendarSchedule.NextAfter(task, after));
    }

    [Fact]
    public void NextRunUtc_IsNullWhenNotPending()
    {
        var task = Daily();
        task.NextRunAt = new DateTime(2026, 9, 10, 9, 0, 0, DateTimeKind.Utc);
        task.Status = CalendarTaskStatus.Paused;

        Assert.Null(CalendarSchedule.NextRunUtc(task));
    }

    [Fact]
    public void NextRunUtc_IsNullOnceTheRunCountIsExhausted()
    {
        var task = Daily();
        task.EndAfter = 2;
        task.RunCount = 2;
        task.NextRunAt = new DateTime(2026, 9, 10, 9, 0, 0, DateTimeKind.Utc);

        Assert.Null(CalendarSchedule.NextRunUtc(task));
    }

    [Fact]
    public void NextRunUtc_OneOffThatAlreadyRan_NeverRunsAgain()
    {
        var task = new CalendarTask
        {
            Title = "Once",
            Description = "Do it",
            TaskType = CalendarTaskType.OneOff,
            DueDate = new DateTime(2026, 9, 1),
            DueTime = "09:00",
            LastRunAt = new DateTime(2026, 9, 1, 9, 0, 5, DateTimeKind.Utc),
            Schedule = new CalendarScheduleOptions { TimeZoneId = "UTC" }
        };

        Assert.Null(CalendarSchedule.NextRunUtc(task));
    }

    [Fact]
    public void NextRunUtc_PrefersAnExplicitOverride()
    {
        var task = Daily();
        task.NextRunAt = new DateTime(2026, 9, 10, 9, 0, 0, DateTimeKind.Utc);
        task.Schedule.NextOverrideUtc = new DateTime(2026, 9, 8, 15, 0, 0, DateTimeKind.Utc);

        Assert.Equal(task.Schedule.NextOverrideUtc, CalendarSchedule.NextRunUtc(task));
    }

    [Fact]
    public void FirstRunUtc_ConvertsFromTheTaskTimeZone()
    {
        // 09:00 in London during BST is 08:00 UTC.
        var task = Daily("09:00", "Europe/London");
        task.DueDate = new DateTime(2026, 7, 1);

        Assert.Equal(new DateTime(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc), CalendarSchedule.FirstRunUtc(task));
    }

    [Fact]
    public void ToUtc_NonexistentSpringForwardTime_RunsAtTheFirstValidMinute()
    {
        // Clocks go forward at 01:00 GMT on 29 March 2026 in London; 01:30 local does not exist.
        var utc = CalendarSchedule.ToUtc(new DateTime(2026, 3, 29, 1, 30, 0), "Europe/London");

        Assert.Equal(new DateTime(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc), utc);
    }

    [Fact]
    public void Validate_RejectsWhatTheEditorMustCatch()
    {
        var noTitle = Daily();
        noTitle.Title = " ";
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(noTitle));

        var badTime = Daily("9am");
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(badTime));

        var watchNoInterval = new CalendarTask { Title = "W", Objective = "Check", IsWatch = true };
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(watchNoInterval));

        var weekdaysOnWeekly = Daily();
        weekdaysOnWeekly.Recurrence = RecurrenceType.Weekly;
        weekdaysOnWeekly.Schedule.WeekdaysOnly = true;
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(weekdaysOnWeekly));

        var endBeforeStart = Daily();
        endBeforeStart.EndDate = new DateTime(2026, 8, 1);
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(endBeforeStart));

        var unknownPolicy = Daily();
        unknownPolicy.Schedule.NotificationPolicy = "sometimes";
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(unknownPolicy));

        CalendarSchedule.Validate(Daily());
    }

    [Fact]
    public void Describe_ReadsLikeAHuman()
    {
        var task = Daily();
        task.Schedule.WeekdaysOnly = true;

        Assert.Equal("Weekdays at 09:00 · UTC", CalendarSchedule.Describe(task));
    }

    [Fact]
    public void InitialNextRunUtc_RepeatingTaskThatStartedInThePast_PicksUpAfterNow()
    {
        var task = Daily();
        var now = new DateTime(2026, 9, 5, 14, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 9, 6, 9, 0, 0, DateTimeKind.Utc), CalendarSchedule.InitialNextRunUtc(task, now));
    }

    [Fact]
    public void InitialNextRunUtc_OneOffInThePast_KeepsItsTimeSoItRunsOnce()
    {
        var task = Daily();
        task.TaskType = CalendarTaskType.OneOff;
        task.Recurrence = null;
        var now = new DateTime(2026, 9, 5, 14, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc), CalendarSchedule.InitialNextRunUtc(task, now));
    }

    [Fact]
    public void InitialNextRunUtc_FutureStart_UsesTheFirstRun()
    {
        var task = Daily();
        var now = new DateTime(2026, 8, 20, 14, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc), CalendarSchedule.InitialNextRunUtc(task, now));
    }
}
