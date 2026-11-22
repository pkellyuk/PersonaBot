using Automaton.Core.Models;
using Automaton.Core.Services;
using PersonaBot;
using Xunit;

/// <summary>
/// Bookings run by Automaton's scheduler through PersonaBot's chats (PERSONAS.md §4): what the chat is
/// asked to run, and how the booking stands afterwards. Each test books in its own far-future week and
/// starts the run with the scheduler's "run now".
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class BookingSchedulerTests
{
    private static readonly PersonaStore Personas = new();

    private static DateTime Week(int n) => new DateTime(2041, 1, 7, 0, 0, 0, DateTimeKind.Local).AddDays(7 * n); // Mondays

    private static Booking At(DateTime start, BookingRepeat repeat = BookingRepeat.None, string title = "Open the browser") =>
        new() { PersonaId = "researcher", Title = title, Instructions = "Open Firefox and load a page.", Start = start, DurationMinutes = 15, Repeat = repeat };

    /// <summary>Runs the booking now and waits until the scheduler has finished with it.</summary>
    private static async Task RunNow(BookingScheduler bookings, string taskId)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(string id) { if (id == taskId) settled.TrySetResult(); }
        bookings.Settled += Done;
        try
        {
            Assert.True(await bookings.Scheduler.RunNowAsync(taskId));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { bookings.Settled -= Done; }
    }

    [Fact]
    public async Task ABookingRunsInItsBotsChatAndIsCompleted()
    {
        var calendar = new PersonaCalendar(Personas);
        var booking = await calendar.CreateAsync(At(Week(0).AddHours(10).AddMinutes(48)));
        try
        {
            BookingStart? started = null;
            var bookings = new BookingScheduler((start, _) => { started = start; return Task.FromResult<string?>("Firefox opened."); });
            await RunNow(bookings, booking.TaskId);

            Assert.NotNull(started);
            Assert.Equal((booking.TaskId, "researcher", "persona-researcher"), (started!.TaskId, started.PersonaId, started.ProjectId));
            Assert.False(string.IsNullOrWhiteSpace(started.ChatId));
            Assert.StartsWith("[Scheduled run · Open the browser]", started.Prompt);
            Assert.Contains("Open Firefox and load a page.", started.Prompt);
            Assert.DoesNotContain("calendar_control", started.Prompt);

            var task = await new CalendarService().GetTaskAsync(booking.TaskId);
            Assert.Equal(CalendarTaskStatus.Completed, task!.Status);
            Assert.False(task.IsClaimed);
            var record = Assert.Single(await new CalendarService().ListRunsAsync(booking.TaskId));
            Assert.Equal(("Succeeded", "Firefox opened."), (record.Outcome, record.Summary));
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Fact]
    public async Task ABookingThatCannotStartYetStaysDueWithNothingRecorded()
    {
        var calendar = new PersonaCalendar(Personas);
        var booking = await calendar.CreateAsync(At(Week(1).AddHours(9)));
        try
        {
            var bookings = new BookingScheduler((_, _) => throw new CalendarTurnBusyException("A bot is working."));
            await RunNow(bookings, booking.TaskId);
            var task = await new CalendarService().GetTaskAsync(booking.TaskId);
            Assert.Equal(CalendarTaskStatus.Pending, task!.Status);
            Assert.False(task.IsClaimed);
            Assert.NotNull(task.NextRunAt);
            Assert.Empty(await new CalendarService().ListRunsAsync(booking.TaskId));
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Fact]
    public async Task AStoppedRunIsRecordedAndTheBookingMovesOnInsteadOfStayingPaused()
    {
        var calendar = new PersonaCalendar(Personas);
        var once = await calendar.CreateAsync(At(Week(2).AddHours(9)));
        var daily = await calendar.CreateAsync(At(Week(2).AddHours(11), BookingRepeat.Daily, "Morning check"));
        try
        {
            var bookings = new BookingScheduler((_, _) => throw new InvalidOperationException("The run was stopped."));
            await RunNow(bookings, once.TaskId);
            await RunNow(bookings, daily.TaskId);

            var first = await new CalendarService().GetTaskAsync(once.TaskId);
            Assert.Equal(CalendarTaskStatus.Completed, first!.Status);
            Assert.Equal("The run was stopped.", first.LastRunError);
            Assert.Equal("Failed", Assert.Single(await new CalendarService().ListRunsAsync(once.TaskId)).Outcome);

            var repeating = await new CalendarService().GetTaskAsync(daily.TaskId);
            Assert.Equal(CalendarTaskStatus.Pending, repeating!.Status);
            Assert.True(repeating.NextRunAt > DateTime.UtcNow);
        }
        finally
        {
            await calendar.DeleteAsync(once.TaskId);
            await calendar.DeleteAsync(daily.TaskId);
        }
    }
}
