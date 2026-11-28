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

    private void InitializeBookings()
    {
        if (_preview || _bookings != null)
        {
            Trace.WriteLine($"PersonaBotView.InitializeBookings: nothing started (preview={_preview}, already started={_bookings != null})");
            return;
        }
        _bookings = new BookingScheduler((start, token) => Dispatcher.UIThread.InvokeAsync(() => RunBookingAsync(start)));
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
        if (_closing || _booting || _personas == null || _vm == null || _chatStore == null)
            throw new CalendarTurnBusyException(Loc.Text("The Linux computer is not running yet."));
        if (persona == null) throw new InvalidOperationException(Loc.Text("The bot this booking was for no longer exists."));
        if (_run != null || _background.Count > 0 || !ComposerReady || _pausePending || _guiding)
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
        if (persona.Id != _persona.Id) await SwitchPersonaAsync(persona);
        // The chat it was booked from, when that is one of this bot's chats here; else the bot's open chat.
        if (start.ChatId != null && _chatStore.ProjectId == start.ProjectId && _chatStore.ActiveId != start.ChatId && _chatStore.Chats.Any(c => c.Id == start.ChatId))
            await SwitchChatAsync(start.ChatId);
        if (_persona.Id != persona.Id || _chat == null || _run != null || !ComposerReady)
        {
            Trace.TraceWarning($"PersonaBotView.RunBookingAsync: {persona.Id}'s chat could not be opened for {start.TaskId}; it stays due");
            throw new CalendarTurnBusyException(Loc.Text("The bot's chat could not be opened."));
        }
        var outcome = BookingOutcome.Failed;
        string? said = Loc.Text("The run did not finish.");
        await StartRunAsync(start.Prompt, null, ended: (how, text) => { outcome = how; said = text; });
        Trace.WriteLine($"PersonaBotView.RunBookingAsync exit: {start.TaskId} {outcome}");
        return outcome switch
        {
            BookingOutcome.Succeeded => said,
            BookingOutcome.Stopped => throw new InvalidOperationException(Loc.Text("The run was stopped.")),
            _ => throw new InvalidOperationException(string.IsNullOrWhiteSpace(said) ? Loc.Text("The run failed.") : said)
        };
    }
}
