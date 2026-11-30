using System.Diagnostics;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;

namespace PersonaBot;

/// <summary>How a booking's run ended in its chat.</summary>
public enum BookingOutcome
{
    Succeeded,
    Stopped,
    Failed,
    NeedsAttention
}

/// <summary>A booking that Automaton's scheduler has started: whose it is, which chat it was made for, and what the bot is told.</summary>
public sealed record BookingStart(string TaskId, string PersonaId, string? ProjectId, string? ChatId, string Title, string Prompt);

/// <summary>
/// Starts bookings when their time comes (PERSONAS.md §4) with Automaton's own
/// <see cref="CalendarSchedulerService"/>: it polls, claims the run, records it, moves the schedule on
/// and clears claims left by a crash. The scheduler runs a turn through
/// <see cref="IRemoteConversationService"/>, which this class implements over PersonaBot's chats: the
/// host supplies <c>run</c>, which opens the bot's chat, runs <see cref="BookingStart.Prompt"/> there and
/// returns the bot's last reply. <c>run</c> throws <see cref="CalendarTurnBusyException"/> while a bot
/// is working (the scheduler then tries again at its next poll, recording nothing) and any other
/// exception when the run was stopped or failed.
///
/// One difference from Automaton: its scheduler pauses a schedule whose run failed or was stopped, and
/// PersonaBot's calendar has no "resume". So such a booking is moved straight on to its next occurrence
/// (a one-off is completed): the failure is in the run history, and it never starts again by itself.
/// </summary>
public sealed class BookingScheduler : IRemoteConversationService
{
    private readonly Func<BookingStart, CancellationToken, Task<string?>> _run;
    private readonly CalendarService _calendar = new();
    private readonly Automaton.Core.Services.ConfigDatabase _db;
    private readonly PersonaStore _personas;
    private readonly string? _machineId;

    public BookingScheduler(PersonaStore personas, Func<BookingStart, CancellationToken, Task<string?>> run, string? machineId = null)
    {
        _personas = personas ?? throw new ArgumentNullException(nameof(personas));
        _run = run ?? throw new ArgumentNullException(nameof(run));
        _machineId = machineId;
        _db = PersonaBotDatabase.EnsureReady();
        Scheduler = new CalendarSchedulerService(_calendar, this, inboxService: null, workHost: null, resolveRunTarget: ResolveRunTarget);
        Scheduler.TaskRunningChanged += (taskId, running) =>
        {
            if (!running) _ = SettleAsync(taskId);
        };
        Trace.WriteLine($"BookingScheduler ctor: owner {Scheduler.Owner}");
    }

    /// <summary>Automaton's scheduler, for starting, stopping and running a booking now.</summary>
    public CalendarSchedulerService Scheduler { get; }

    /// <summary>Raised with the task id once a run has ended and its booking has been moved on.</summary>
    public event Action<string>? Settled;

    private Dictionary<string, object?>? ReadBooking(string taskId) =>
        _db.Query("SELECT PersonaId, DurationMinutes, NeedsDesktop FROM PersonaBotBookings WHERE TaskId = @Id",
            ChatStore.P("@Id", taskId)).FirstOrDefault();

    // Resolve against PersonaBot's saved threads as well as the conversation history. A new,
    // empty chat can exist before there is any conversation state for Automaton to find.
    private string? ResolveRunTarget(CalendarTask task, string? resolved)
    {
        if (ReadBooking(task.Id) is not { } booking) return resolved;
        var persona = _personas.All.FirstOrDefault(item => item.Id == (string)booking["PersonaId"]!)
            ?? throw new CalendarNeedsInputException(Loc.Text("The bot this booking was for no longer exists."));
        var project = _machineId == null ? persona.ProjectId : MachineSessions.ProjectId(_machineId, persona);
        var configured = task.Schedule.TargetSessionId;
        var target = configured ?? resolved;

        if (!string.IsNullOrWhiteSpace(target))
        {
            var slash = target.LastIndexOf('/');
            var chatId = target[(slash + 1)..];
            var targetProject = slash < 0 ? project : target[..slash];
            if ((targetProject == project || targetProject == persona.ProjectId || targetProject.StartsWith("personabot-vm-", StringComparison.Ordinal))
                && ChatStore.ExistingChat(targetProject, chatId))
            {
                if (targetProject == project) return project + "/" + chatId;
                // A different VM can claim the booking. Record the local chat that will actually run it,
                // while keeping the booking's original target for when that VM is open again.
                var local = new ChatStore(project, projectName: persona.Name);
                return local.StateId(local.ActiveId);
            }
        }

        _db.ExecuteInTransaction((_, _) =>
        {
            var chat = ChatStore.CreateForBooking(project, persona.Name, task.Title);
            target = project + "/" + chat.Id;
            var changed = _db.Execute("""
                UPDATE CalendarTasks
                SET ScheduleJson = json_set(CASE WHEN json_valid(ScheduleJson) THEN ScheduleJson ELSE '{}' END,
                    '$.TargetSessionId', @Target)
                WHERE Id = @Id AND
                    (CASE WHEN json_valid(ScheduleJson) THEN json_extract(ScheduleJson, '$.TargetSessionId') END) IS @Configured
                """, ChatStore.P("@Target", target), ChatStore.P("@Id", task.Id), ChatStore.P("@Configured", configured));
            if (changed != 1) throw new CalendarTurnBusyException("The booking's chat changed while it was being opened.");
        });
        return target;
    }

    /// <summary>Automaton's "run this prompt in this chat": a scheduled run of a PersonaBot booking.</summary>
    public async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory,
        string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
        string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarTaskId)) throw new NotSupportedException("PersonaBot only runs calendar bookings through Automaton's scheduler.");
        Trace.WriteLine($"BookingScheduler.SendMessageWithStreamingAsync enter: task {calendarTaskId}, chat {stateId}");
        var extra = ReadBooking(calendarTaskId);
        var task = await _calendar.GetTaskAsync(calendarTaskId);
        if (extra == null || task == null) throw new InvalidOperationException("This calendar entry is not one of PersonaBot's bookings.");
        // ChatStore.StateId: "<project>/<chat>".
        var slash = stateId?.LastIndexOf('/') ?? -1;
        var start = new BookingStart(task.Id, (string)extra["PersonaId"]!, slash > 0 ? stateId![..slash] : null, slash > 0 ? stateId![(slash + 1)..] : null, task.Title,
            BuildPrompt(task, Convert.ToInt32(extra["DurationMinutes"]), Convert.ToInt64(extra["NeedsDesktop"]) != 0));
        var reply = await _run(start, cancellationToken);
        Trace.WriteLine($"BookingScheduler.SendMessageWithStreamingAsync exit: task {calendarTaskId} replied {reply?.Length ?? 0} chars");
        var transcript = new RemoteConversationTranscript { StateId = stateId ?? "", DisplayName = displayName ?? "" };
        if (!string.IsNullOrWhiteSpace(reply)) transcript.Messages.Add(new RemoteConversationTranscriptMessage { Id = Guid.NewGuid().ToString(), Role = "assistant", Content = reply });
        return transcript;
    }

    public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("PersonaBot only runs calendar bookings through Automaton's scheduler.");

    /// <summary>Nothing to clear: PersonaBot's chats are its own (<see cref="ChatStore"/>).</summary>
    public void ClearConversation(string stateId) => Trace.WriteLine($"BookingScheduler.ClearConversation: ignored for {stateId}");

    /// <summary>
    /// What the bot is told when its booking starts, after Automaton's "[Scheduled run · title]". Automaton's own
    /// prompt names tools PersonaBot's bots don't have (calendar_control, question), so this one is used instead.
    /// </summary>
    public static string BuildPrompt(CalendarTask task, int durationMinutes, bool needsDesktop)
    {
        ArgumentNullException.ThrowIfNull(task);
        return $"[Scheduled run · {task.Title}]\n" +
            $"This is your calendar booking ({durationMinutes} minutes{(needsDesktop ? ", with the desktop" : ", without the desktop")}). " +
            "PersonaBot's calendar started it; nobody typed this message. Do this now:\n\n" +
            (task.Description ?? "").Trim() +
            "\n\nGive a short result when you finish. Don't rebook, complete or delete this booking: the calendar moves it on by itself.";
    }

    /// <summary>After a run: a booking the scheduler paused (its run failed or was stopped) moves on to its next occurrence.</summary>
    private async Task SettleAsync(string taskId)
    {
        try
        {
            var task = await _calendar.GetTaskAsync(taskId);
            var ours = task != null && _db.Query("SELECT TaskId FROM PersonaBotBookings WHERE TaskId = @Id", ChatStore.P("@Id", taskId)).Count > 0;
            if (task is { Status: CalendarTaskStatus.Paused } && ours)
            {
                var next = CalendarSchedule.NextAfter(task, DateTime.UtcNow);
                Trace.WriteLine($"BookingScheduler.SettleAsync: {taskId}'s run did not succeed ({task.LastRunError}); next {(next == null ? "none (completed)" : next.Value.ToString("O"))}");
                await _calendar.SetNextAsync(taskId, next);
                await _calendar.SetStatusAsync(taskId, next == null ? CalendarTaskStatus.Completed : CalendarTaskStatus.Pending);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"BookingScheduler.SettleAsync: {taskId} could not be moved on: {ex.Message}");
        }
        Settled?.Invoke(taskId);
    }
}
