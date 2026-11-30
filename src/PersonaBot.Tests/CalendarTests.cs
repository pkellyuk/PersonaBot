using Automaton.Core.Services;
using PersonaBot;
using Xunit;

/// <summary>
/// The personas' calendar over Automaton's CalendarTasks: bookings per bot, and desktop bookings that
/// never overlap (PERSONAS.md §5). Each test books in its own far-future week so tests can't collide.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class CalendarTests
{
    [Fact]
    public async Task MinuteRecurrencePersistsAndUsesAutomatonsScheduler()
    {
        var calendar = new PersonaCalendar(new PersonaStore());
        var start = new DateTime(2060, 2, 2, 3, 0, 0);
        var booking = await calendar.CreateAsync(new Booking { PersonaId = "researcher", Title = "Every 30 minutes", Instructions = "Inspect a test page",
            Start = start, DurationMinutes = 15, NeedsDesktop = false, Repeat = BookingRepeat.Interval, RepeatMinutes = 30 });
        try
        {
            var restored = await calendar.GetAsync(booking.TaskId);
            Assert.Equal(BookingRepeat.Interval, restored!.Repeat); Assert.Equal(30, restored.RepeatMinutes);
            var listed = (await calendar.ListAsync(start, start.AddHours(1))).Where(b => b.TaskId == booking.TaskId).ToArray();
            Assert.Equal(new[] { start, start.AddMinutes(30) }, listed.Select(b => b.Start));
            var task = await new CalendarService().GetTaskAsync(booking.TaskId);
            Assert.Equal(Automaton.Core.Models.RecurrenceType.Minutely, task!.Recurrence);
            Assert.Equal(30, task.RecurrenceInterval);
            await calendar.UpdateAsync(restored with { RepeatMinutes = 10, DurationMinutes = 5 });
            Assert.Equal(10, (await calendar.GetAsync(booking.TaskId))!.RepeatMinutes);
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Fact]
    public async Task MinuteDesktopBookingsCannotOverlapTheirOwnNextOccurrence()
    {
        var calendar = new PersonaCalendar(new PersonaStore());
        await Assert.ThrowsAsync<ArgumentException>(() => calendar.CreateAsync(new Booking { PersonaId = "researcher", Title = "Overlap", Instructions = "Test",
            Start = new DateTime(2060, 2, 2), DurationMinutes = 30, Repeat = BookingRepeat.Interval, RepeatMinutes = 10 }));
    }
    private static readonly PersonaStore Personas = new();

    private static DateTime Week(int n) => new DateTime(2031, 1, 6, 0, 0, 0, DateTimeKind.Local).AddDays(7 * n); // Mondays

    private static Booking At(string persona, DateTime start, int minutes = 30, bool desktop = true, BookingRepeat repeat = BookingRepeat.None, string title = "Work") =>
        new() { PersonaId = persona, Title = title, Instructions = "Do the work.", Start = start, DurationMinutes = minutes, NeedsDesktop = desktop, Repeat = repeat };

    [Fact]
    public async Task ABookingIsAnAutomatonCalendarTaskForThePersonasChat()
    {
        var calendar = new PersonaCalendar(Personas);
        var start = Week(0).AddHours(9);
        var booking = await calendar.CreateAsync(At("accountant", start, 90, title: "Reconcile November"));
        var task = await new CalendarService().GetTaskAsync(booking.TaskId);
        Assert.NotNull(task);
        Assert.Equal("Reconcile November", task!.Title);
        Assert.Equal("Do the work.", task.Description);
        Assert.Equal("09:00", task.DueTime);
        Assert.StartsWith("persona-accountant/", task.Schedule.TargetSessionId);
        Assert.Contains("persona:accountant", task.Tags);
        var listed = Assert.Single(await calendar.ListAsync(Week(0), Week(1)));
        Assert.Equal((start, 90, "accountant"), (listed.Start, listed.DurationMinutes, listed.PersonaId));
        await calendar.DeleteAsync(booking.TaskId);
        Assert.Empty(await calendar.ListAsync(Week(0), Week(1)));
    }

    [Fact]
    public async Task OverlappingDesktopBookingsAreRefusedWithFreeTimes()
    {
        var calendar = new PersonaCalendar(Personas);
        var nine = Week(1).AddHours(9);
        await calendar.CreateAsync(At("accountant", nine, 60, title: "Reconcile"));
        await calendar.CreateAsync(At("coder", nine.AddHours(1), 30));
        var clash = await Assert.ThrowsAsync<BookingClashException>(() => calendar.CreateAsync(At("researcher", nine.AddMinutes(30), 60)));
        Assert.Equal("Accountant", clash.Holder);
        Assert.Contains("Reconcile", clash.Message);
        // 10:00 to 10:30 is the Coder's, so the first hour free from 09:30 starts at 10:30.
        Assert.Equal([nine.AddMinutes(90), nine.AddMinutes(150), nine.AddMinutes(210)], clash.FreeSlots);
        // Work that doesn't need the desktop can overlap; back to back is fine too.
        await calendar.CreateAsync(At("researcher", nine.AddMinutes(30), 60, desktop: false));
        await calendar.CreateAsync(At("researcher", nine.AddMinutes(90), 30));
        Assert.Equal(4, (await calendar.ListAsync(Week(1), Week(2))).Count);
    }

    [Fact]
    public async Task RepeatingBookingsClashOnAnyRepeat()
    {
        var calendar = new PersonaCalendar(Personas);
        var thursday = Week(3).AddDays(3).AddHours(14);
        await calendar.CreateAsync(At("coder", thursday, 60));
        // Weekdays at 14:30 from Monday reaches Thursday's booking.
        await Assert.ThrowsAsync<BookingClashException>(() => calendar.CreateAsync(At("admin-helper", Week(3).AddHours(14.5), 30, repeat: BookingRepeat.Weekdays)));
        var daily = await calendar.CreateAsync(At("admin-helper", Week(3).AddHours(16), 30, repeat: BookingRepeat.Weekdays));
        var week = await calendar.ListAsync(Week(3), Week(4));
        Assert.Equal(5, week.Count(b => b.TaskId == daily.TaskId));
        Assert.All(week.Where(b => b.TaskId == daily.TaskId), b => Assert.Equal(BookingRepeat.Weekdays, b.Repeat));
    }

    [Fact]
    public async Task MovingABookingIgnoresItselfButNotOthers()
    {
        var calendar = new PersonaCalendar(Personas);
        var ten = Week(5).AddHours(10);
        var mine = await calendar.CreateAsync(At("researcher", ten, 60));
        await calendar.CreateAsync(At("accountant", ten.AddHours(2), 60));
        var moved = await calendar.UpdateAsync(mine with { Start = ten.AddMinutes(30) });
        Assert.Equal(ten.AddMinutes(30), Assert.Single(await calendar.ListAsync(ten, ten.AddHours(1.5)), b => b.TaskId == mine.TaskId).Start);
        await Assert.ThrowsAsync<BookingClashException>(() => calendar.UpdateAsync(moved with { Start = ten.AddHours(2.5) }));
    }

    [Fact]
    public async Task MovingOneOccurrenceAcrossWeeksAndDeletingItLeavesTheSeriesScheduled()
    {
        var calendar = new PersonaCalendar(Personas);
        var start = Week(11).AddHours(9);
        var destination = start.AddDays(-2).AddHours(2);
        var series = await calendar.CreateAsync(At("researcher", start, repeat: BookingRepeat.Weekly));
        try
        {
            await calendar.MoveAsync(series, destination, wholeSeries: false);
            var moved = Assert.Single(await calendar.ListAsync(destination.Date, destination.Date.AddDays(1)));
            Assert.Equal((series.TaskId, destination, start), (moved.TaskId, moved.Start, moved.OriginalStart!.Value));
            Assert.Empty(await calendar.ListAsync(start.Date, start.Date.AddDays(1)));
            var service = new CalendarService();
            var stored = (await service.GetTaskAsync(series.TaskId))!;
            Assert.Equal(CalendarSchedule.ToUtc(destination, stored.Schedule.TimeZoneId), CalendarSchedule.NextRunUtc(stored));
            var next = CalendarSchedule.ToUtc(start.AddDays(7), stored.Schedule.TimeZoneId);
            Assert.Equal(next, CalendarSchedule.NextAfter(stored, stored.NextRunAt!.Value));

            await calendar.DeleteOccurrenceAsync(moved);
            Assert.Empty(await calendar.ListAsync(destination.Date, destination.Date.AddDays(1)));
            Assert.Equal(next, CalendarSchedule.NextRunUtc((await service.GetTaskAsync(series.TaskId))!));
            Assert.Equal(start.AddDays(7), Assert.Single(await calendar.ListAsync(start.AddDays(7), start.AddDays(8))).Start);
        }
        finally { await calendar.DeleteAsync(series.TaskId); }
    }

    [Fact]
    public async Task DeletingOneIntervalOccurrenceSkipsJustThatTimeAndRejectsAStaleMove()
    {
        var calendar = new PersonaCalendar(Personas);
        var start = Week(-13).AddHours(9);
        var series = await calendar.CreateAsync(At("researcher", start, minutes: 15, repeat: BookingRepeat.Interval));
        try
        {
            var second = Assert.Single(await calendar.ListAsync(start.AddMinutes(25), start.AddMinutes(35)));
            await Assert.ThrowsAsync<BookingClashException>(() => calendar.MoveAsync(second, start.AddMinutes(5), wholeSeries: false));
            await calendar.DeleteOccurrenceAsync(second);
            await Assert.ThrowsAsync<InvalidOperationException>(() => calendar.MoveAsync(second, start.AddMinutes(40), wholeSeries: false));
            Assert.Equal(new[] { start, start.AddHours(1) },
                (await calendar.ListAsync(start, start.AddMinutes(65))).Select(entry => entry.Start));
            var stored = (await new CalendarService().GetTaskAsync(series.TaskId))!;
            Assert.Equal(CalendarSchedule.ToUtc(start.AddHours(1), stored.Schedule.TimeZoneId),
                CalendarSchedule.NextAfter(stored, stored.NextRunAt!.Value));
        }
        finally { await calendar.DeleteAsync(series.TaskId); }
    }

    [Fact]
    public async Task MovingTheWholeWeekdaySeriesShiftsTheAnchorAndRetainsItsSkippedOccurrences()
    {
        var calendar = new PersonaCalendar(Personas);
        var friday = Week(15).AddDays(4).AddHours(9);
        var monday = friday.AddDays(3);
        var series = await calendar.CreateAsync(At("researcher", friday, repeat: BookingRepeat.Weekdays));
        try
        {
            var next = Assert.Single(await calendar.ListAsync(monday.Date, monday.Date.AddDays(1)));
            await calendar.DeleteOccurrenceAsync(next);
            var service = new CalendarService();
            var target = (await service.GetTaskAsync(series.TaskId))!.Schedule.TargetSessionId;
            await calendar.MoveAsync(series, monday.AddHours(1), wholeSeries: true);
            var actual = (await service.GetTaskAsync(series.TaskId))!;
            Assert.Equal(target, actual.Schedule.TargetSessionId);
            Assert.Equal(new[] { monday.AddHours(1), monday.AddDays(2).AddHours(1) },
                (await calendar.ListAsync(friday.Date, monday.Date.AddDays(3))).Select(entry => entry.Start));
            var entry = Assert.Single(await calendar.ListAsync(monday.Date, monday.Date.AddDays(1)));
            await calendar.DeleteSeriesAsync(entry);
            Assert.Null(await calendar.GetAsync(series.TaskId));
        }
        finally
        {
            if (await calendar.GetAsync(series.TaskId) != null) await calendar.DeleteAsync(series.TaskId);
        }
    }

    [Fact]
    public async Task BookingsNeedATitleInstructionsAndASensibleLength()
    {
        var calendar = new PersonaCalendar(Personas);
        var start = Week(7).AddHours(9);
        await Assert.ThrowsAsync<ArgumentException>(() => calendar.CreateAsync(At("coder", start) with { Title = " " }));
        await Assert.ThrowsAsync<ArgumentException>(() => calendar.CreateAsync(At("coder", start) with { Instructions = "" }));
        await Assert.ThrowsAsync<ArgumentException>(() => calendar.CreateAsync(At("coder", start, 2)));
        await Assert.ThrowsAsync<ArgumentException>(() => calendar.CreateAsync(At("nobody", start)));
    }

    [Fact]
    public void OccurrencesFollowTheRepeat()
    {
        var monday = Week(9).AddHours(8);
        Assert.Equal(5, PersonaCalendar.Occurrences(At("coder", monday, repeat: BookingRepeat.Weekdays), monday.AddDays(7)).Count());
        Assert.Equal(7, PersonaCalendar.Occurrences(At("coder", monday, repeat: BookingRepeat.Daily), monday.AddDays(7)).Count());
        Assert.Equal(2, PersonaCalendar.Occurrences(At("coder", monday, repeat: BookingRepeat.Weekly), monday.AddDays(14)).Count());
        Assert.Single(PersonaCalendar.Occurrences(At("coder", monday), monday.AddDays(14)));
    }
}
