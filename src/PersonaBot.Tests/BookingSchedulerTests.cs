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
    private static async Task RunNow(BookingScheduler bookings, string taskId, bool manualRetry = false)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(string id) { if (id == taskId) settled.TrySetResult(); }
        bookings.Settled += Done;
        try
        {
            Assert.True(await bookings.Scheduler.RunNowAsync(taskId, manualRetry));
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
            var bookings = new BookingScheduler(Personas, (start, _) => { started = start; return Task.FromResult<string?>("Firefox opened."); });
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
            var activity = Assert.Single(ActivityLog.Read(new(ActivityStatus.Success, booking.Title)).Items,
                item => item.Id == $"booking:{record.Id}");
            Assert.Equal((true, started.ChatId, "Firefox opened."), (activity.Scheduled, activity.ChatId, activity.Detail));
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Fact]
    public async Task ADeletedTargetIsReplacedAndTheNextRunReusesTheNewChat()
    {
        var calendar = new PersonaCalendar(Personas);
        var persona = Personas.Get("researcher");
        var chats = new ChatStore(persona.ProjectId);
        var previous = chats.ActiveId;
        var original = chats.Create();
        var booking = await calendar.CreateAsync(At(Week(3).AddHours(9), BookingRepeat.Daily, "Daily digest"));
        try
        {
            chats.Activate(previous);
            chats.Delete(original.Id);
            var count = chats.Chats.Count;
            var runs = new List<BookingStart>();
            var bookings = new BookingScheduler(Personas, (start, _) =>
            {
                runs.Add(start);
                return Task.FromResult<string?>("Digest ready.");
            });
            await RunNow(bookings, booking.TaskId);
            await RunNow(bookings, booking.TaskId);

            Assert.Equal(2, runs.Count);
            var replacement = Assert.Single(chats.Chats, chat => chat.Id == runs[0].ChatId);
            Assert.Equal((count + 1, previous), (chats.Chats.Count, chats.ActiveId));
            Assert.Equal("Daily digest", replacement.Title);
            Assert.Equal(replacement.Id, runs[1].ChatId);
            var service = new CalendarService();
            var task = await service.GetTaskAsync(booking.TaskId);
            Assert.Equal(chats.StateId(replacement.Id), task!.Schedule.TargetSessionId);
            Assert.All(await service.ListRunsAsync(booking.TaskId), run =>
                Assert.Equal((chats.StateId(replacement.Id), "Succeeded"), (run.SessionId, run.Outcome)));
            var history = ActivityLog.ReadBookingRuns(booking.TaskId);
            Assert.Equal(2, history.Items.Count);
            Assert.True(history.Items[0].StartedAt >= history.Items[1].StartedAt);
            Assert.Equal(history.Items[1], Assert.Single(ActivityLog.ReadBookingRuns(booking.TaskId, offset: 1).Items));
        }
        finally
        {
            await calendar.DeleteAsync(booking.TaskId);
        }
    }

    [Fact]
    public async Task ABookingThatCannotStartYetStaysDueWithNothingRecorded()
    {
        var calendar = new PersonaCalendar(Personas);
        var booking = await calendar.CreateAsync(At(Week(1).AddHours(9)));
        try
        {
            var bookings = new BookingScheduler(Personas, (_, _) => throw new CalendarTurnBusyException("A bot is working."));
            await RunNow(bookings, booking.TaskId);
            var task = await new CalendarService().GetTaskAsync(booking.TaskId);
            Assert.Equal(CalendarTaskStatus.Pending, task!.Status);
            Assert.False(task.IsClaimed);
            Assert.NotNull(task.NextRunAt);
            Assert.Empty(await new CalendarService().ListRunsAsync(booking.TaskId));
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Theory]
    [InlineData(false, ActivityStatus.Success)]
    [InlineData(true, ActivityStatus.NeedsAttention)]
    public async Task AManualRetryRecordsItsOutcomeWithoutMovingTheRecurringSchedule(bool becameBusy, ActivityStatus status)
    {
        var calendar = new PersonaCalendar(Personas);
        var booking = await calendar.CreateAsync(At(Week(5).AddHours(9), BookingRepeat.Daily, "Retry the digest"));
        try
        {
            var service = new CalendarService();
            var before = await service.GetTaskAsync(booking.TaskId);
            var bookings = new BookingScheduler(Personas, (_, _) => becameBusy
                ? throw new CalendarTurnBusyException("A bot is working.")
                : Task.FromResult<string?>("Digest ready."));
            await RunNow(bookings, booking.TaskId, manualRetry: true);

            var after = await service.GetTaskAsync(booking.TaskId);
            Assert.Equal((before!.NextRunAt, before.Status, before.RunCount), (after!.NextRunAt, after.Status, after.RunCount));
            Assert.Equal(status, Assert.Single(ActivityLog.ReadBookingRuns(booking.TaskId).Items).Status);
        }
        finally { await calendar.DeleteAsync(booking.TaskId); }
    }

    [Fact]
    public async Task ABookingThatNeedsInputAppearsInTheActivityLog()
    {
        var title = $"Review request {Guid.NewGuid():N}";
        var calendar = new PersonaCalendar(Personas);
        var booking = await calendar.CreateAsync(At(Week(4).AddHours(9), title: title));
        try
        {
            var awaitingInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bookings = new BookingScheduler(Personas, async (_, _) =>
            {
                awaitingInput.TrySetResult();
                await release.Task;
                throw new CalendarNeedsInputException("Choose a report format.");
            });
            var run = RunNow(bookings, booking.TaskId);
            try
            {
                await awaitingInput.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var inProgress = Assert.Single(ActivityLog.Read(new(ActivityStatus.InProgress, title)).Items);
                Assert.True(inProgress.Scheduled);
                Assert.True(inProgress.ChatAvailable);
                Assert.Empty(ActivityLog.ReadBookingRuns(booking.TaskId).Items);
            }
            finally
            {
                release.TrySetResult();
                await run;
            }
            var attention = Assert.Single(ActivityLog.Read(new(ActivityStatus.NeedsAttention, title)).Items);
            Assert.Equal("Choose a report format.", attention.Detail);
            Assert.NotNull(attention.FinishedAt);
            Assert.Single(ActivityLog.Read(new(Search: title)).Items);
            Assert.Equal(attention, Assert.Single(ActivityLog.ReadBookingRuns(booking.TaskId).Items));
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
            var bookings = new BookingScheduler(Personas, (_, _) => throw new InvalidOperationException("The run was stopped."));
            await RunNow(bookings, once.TaskId);
            await RunNow(bookings, daily.TaskId);

            var first = await new CalendarService().GetTaskAsync(once.TaskId);
            Assert.Equal(CalendarTaskStatus.Completed, first!.Status);
            Assert.Equal("The run was stopped.", first.LastRunError);
            Assert.Equal("Failed", Assert.Single(await new CalendarService().ListRunsAsync(once.TaskId)).Outcome);
            Assert.Equal(first.LastRunError, (await calendar.GetAsync(once.TaskId))!.LastRunError);

            var repeating = await new CalendarService().GetTaskAsync(daily.TaskId);
            Assert.Equal(CalendarTaskStatus.Pending, repeating!.Status);
            Assert.True(repeating.NextRunAt > DateTime.UtcNow);
            var week = Week(2);
            var listed = await calendar.ListAsync(week, week.AddDays(1));
            Assert.Equal("The run was stopped.", Assert.Single(listed, booking => booking.TaskId == daily.TaskId).LastRunError);
        }
        finally
        {
            await calendar.DeleteAsync(once.TaskId);
            await calendar.DeleteAsync(daily.TaskId);
        }
    }
}
