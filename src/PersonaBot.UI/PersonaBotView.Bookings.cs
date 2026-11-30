using System.Diagnostics;
using Automaton.Core.Services;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Starts calendar bookings when their time comes (PERSONAS.md §4). Automaton's scheduler does the
/// calendar work (<see cref="BookingScheduler"/>); this is the part it asks PersonaBot for: open the
/// bot's chat and run the booking there as an ordinary instruction, so everything a typed message gets
/// (the queue, Stop, pause, carrying on in the background) applies to it. Bots share one desktop and
/// work one at a time, so a booking that comes due while any bot is working waits, still due, and
/// starts when they have all finished; one missed while PersonaBot was closed starts once when it
/// next opens.
/// </summary>
public sealed partial class PersonaBotView
{
    private BookingScheduler? _bookings;
    // The booking the person was last told is waiting, so the status line says it once.
    private string? _bookingWaitNoted;

    private bool BookingHostReady => !_closing && !_booting && !_vmChanging && _personas != null && _vm != null && _chatStore != null;
    private bool BookingWorkBusy => _run != null || _background.Count > 0 || !ComposerReady || _pausePending || _guiding;

    public async Task<CompanionReply> RunCalendarBookingNowAsync(string? taskId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(taskId) || taskId.Length > 128)
            return new(Error: Loc.Text("Invalid companion request."));
        if (_bookings is not { } bookings || Calendar is not { } calendar)
            return new(Error: Loc.Text("The calendar opens once PersonaBot has started."));
        try
        {
            if (await calendar.GetAsync(taskId) == null)
                return new(Error: Loc.Text("That calendar entry no longer exists."));
            token.ThrowIfCancellationRequested();
            if (!BookingHostReady)
                return new(Error: Loc.Text("The Linux computer is not running yet."));
            if (bookings.Scheduler.IsTaskRunning(taskId))
                return new(Error: Loc.Text("This booking is already running."));
            if (BookingWorkBusy)
                return new(Error: Loc.Text("A bot is working."));
            return await bookings.Scheduler.RunNowAsync(taskId, manualRetry: true)
                ? new(Notice: Loc.Text("Run requested. Follow it in Activity."))
                : new(Error: Loc.Text("This booking is already running or no longer available."));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Trace.TraceWarning($"Calendar booking could not be started: {ex.Message}");
            return new(Error: Loc.Text("Could not start the booking."));
        }
    }

    private void InitializeBookings()
    {
        if (_preview || _bookings != null || _personas == null)
        {
            Trace.WriteLine($"PersonaBotView.InitializeBookings: nothing started (preview={_preview}, already started={_bookings != null})");
            return;
        }
        _bookings = new BookingScheduler(_personas, (start, token) => Dispatcher.UIThread.InvokeAsync(() => RunBookingAsync(start)),
            _machineTabs ? _machine?.Id : null);
        _bookings.Scheduler.RunCompleted += (task, run) =>
        {
            if (run.Outcome is "Failed" or "Needs input")
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closing) return;
                    SetStatus(BookingFailureText(task.Title, run.Summary));
                    if (_calendarOverviewOpen && _calendarWindow?.IsOpen == true) ShowCalendarPanel();
                });
        };
        _lifetime.Token.Register(() => _bookings.Scheduler.Stop());
        _bookings.Scheduler.Start();
        Trace.WriteLine("PersonaBotView.InitializeBookings: Automaton's calendar scheduler started");
    }

    /// <summary>
    /// Runs a due booking in its bot's chat and returns the bot's last reply. Throws
    /// <see cref="CalendarTurnBusyException"/> when it can't start yet (the scheduler tries again shortly).
    /// </summary>
    private async Task<string?> RunBookingAsync(BookingStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var persona = Household.FirstOrDefault(p => p.Id == start.PersonaId);
        if (!BookingHostReady || _chatStore == null)
            throw new CalendarTurnBusyException(Loc.Text("The Linux computer is not running yet."));
        if (persona == null) throw new InvalidOperationException(Loc.Text("The bot this booking was for no longer exists."));
        if (BookingWorkBusy)
        {
            if (_bookingWaitNoted != start.TaskId)
            {
                _bookingWaitNoted = start.TaskId;
                Trace.WriteLine($"PersonaBotView.RunBookingAsync: {start.TaskId} ({start.Title}) is due but waits (run on screen={_run != null}, in the background={_background.Count}, composer ready={ComposerReady}, guiding={_guiding})");
                SetStatus(Loc.Format("{0}'s booking “{1}” is due and starts when the bots have finished.", persona.Name, start.Title));
            }
            throw new CalendarTurnBusyException(Loc.Text("A bot is working."));
        }
        _bookingWaitNoted = null;
        Trace.WriteLine($"PersonaBotView.RunBookingAsync enter: {start.TaskId} ({start.Title}) for {persona.Id} (open now: {_persona.Id}, chat {_chatStore.ActiveId})");
        var project = CompanionProjectId(persona);
        if (start.ProjectId != project)
            throw new CalendarTurnBusyException(Loc.Text("The bot's chat could not be opened."));
        var chatId = start.ChatId;
        if (chatId != null && !ChatStore.ExistingChat(project, chatId))
            throw new CalendarTurnBusyException(Loc.Text("The bot's chat could not be opened."));
        if (persona.Id != _persona.Id) await SwitchChatAsync(chatId, persona: persona);
        else if (chatId != null && _chatStore.ActiveId != chatId) await SwitchChatAsync(chatId);
        if (_run != null || !ComposerReady)
        {
            Trace.TraceWarning($"PersonaBotView.RunBookingAsync: {persona.Id}'s chat could not be opened for {start.TaskId}; it stays due");
            throw new CalendarTurnBusyException(Loc.Text("The bot's chat could not be opened."));
        }
        if (_persona.Id != persona.Id || (chatId != null && _chat?.ChatId != chatId))
            throw new InvalidOperationException(Loc.Text("The bot's chat could not be opened."));
        var outcome = BookingOutcome.Failed;
        string? said = Loc.Text("The run did not finish.");
        await StartRunAsync(start.Prompt, null, ended: (how, text) => { outcome = how; said = text; });
        Trace.WriteLine($"PersonaBotView.RunBookingAsync exit: {start.TaskId} {outcome}");
        return outcome switch
        {
            BookingOutcome.Succeeded => said,
            BookingOutcome.Stopped => throw new CalendarNeedsInputException(Loc.Text("The run was stopped.")),
            BookingOutcome.NeedsAttention => throw new CalendarNeedsInputException(string.IsNullOrWhiteSpace(said)
                ? Loc.Text("Needs attention") : said),
            _ => throw new InvalidOperationException(string.IsNullOrWhiteSpace(said) ? Loc.Text("The run failed.") : said)
        };
    }
}
