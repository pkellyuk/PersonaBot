using System.Globalization;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Models;

/// <summary>
/// A schedule as a form describes it: the fields of the calendar editor, in the words the editor
/// uses, before they become a <see cref="CalendarTask"/>.
/// </summary>
/// <remarks>
/// <para>
/// The desktop's calendar editor and the browser's are two forms over one definition. The desktop
/// builds its task inside its view-model; the browser posts JSON. This is the shared translation,
/// so the two cannot drift on what "repeating every 2 weeks, weekdays, ending after 10 runs" turns
/// into - and so the translation can be tested without either UI.
/// </para>
/// <para>
/// Every field is optional on the wire. <see cref="ApplyTo"/> writes only the fields that were
/// supplied when editing, and the caller decides defaults for a new task by starting from a fresh
/// <see cref="CalendarTask"/>.
/// </para>
/// </remarks>
public sealed class CalendarTaskDraft
{
    public const string KindOnce = "once";
    public const string KindRepeating = "repeating";
    public const string KindCheck = "check";

    public const string EndNever = "never";
    public const string EndAfterRuns = "count";
    public const string EndOnDate = "date";

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>What the assistant does each run. Stored as the description, or the objective for a check.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; set; }

    /// <summary>once, repeating or check.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    /// <summary>The chat the task runs in, as the caller names conversations. Resolved to a target by the caller.</summary>
    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; set; }

    [JsonPropertyName("dueDate")]
    public string? DueDate { get; set; }

    [JsonPropertyName("dueTime")]
    public string? DueTime { get; set; }

    [JsonPropertyName("timeZoneId")]
    public string? TimeZoneId { get; set; }

    /// <summary>Minutely, Hourly, Daily, Weekly or Monthly, for a repeating task.</summary>
    [JsonPropertyName("recurrence")]
    public string? Recurrence { get; set; }

    /// <summary>Repeat units for a repeating task; minutes between checks for a check.</summary>
    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("weekdaysOnly")]
    public bool? WeekdaysOnly { get; set; }

    /// <summary>Scheduled runs may use tools without asking. Null leaves it as it was.</summary>
    [JsonPropertyName("runWithoutAsking")]
    public bool? RunWithoutAsking { get; set; }

    /// <summary>never, count or date.</summary>
    [JsonPropertyName("endMode")]
    public string? EndMode { get; set; }

    [JsonPropertyName("endCount")]
    public int? EndCount { get; set; }

    [JsonPropertyName("endDate")]
    public string? EndDate { get; set; }

    [JsonPropertyName("stopCondition")]
    public string? StopCondition { get; set; }

    /// <summary>changes, all, failures or custom.</summary>
    [JsonPropertyName("notify")]
    public string? Notify { get; set; }

    [JsonPropertyName("notifyCriteria")]
    public string? NotifyCriteria { get; set; }

    /// <summary>run_once or skip.</summary>
    [JsonPropertyName("missed")]
    public string? Missed { get; set; }

    /// <summary>The current observation a check starts from.</summary>
    [JsonPropertyName("baseline")]
    public string? Baseline { get; set; }

    /// <summary>
    /// Writes the draft onto <paramref name="task"/>. Mirrors the desktop editor's EditorTask()
    /// field for field; a new task should be a fresh <see cref="CalendarTask"/> so the editor's
    /// defaults apply, an edit should be a copy of the stored one so unsupplied fields survive.
    /// The target chat is not set here: the caller resolves <see cref="ConversationId"/> to a
    /// state id it has checked belongs to the person.
    /// </summary>
    public void ApplyTo(CalendarTask task)
    {
        if (task == null)
        {
            throw new ArgumentNullException(nameof(task));
        }

        AutomatonDebug.Log($"CalendarTaskDraft.ApplyTo: Entry - taskId={task.Id}, kind={Kind}, title={Title}");

        var kind = (Kind ?? (task.IsWatch ? KindCheck : task.TaskType == CalendarTaskType.Recurring ? KindRepeating : KindOnce))
            .Trim().ToLowerInvariant();
        if (kind is not (KindOnce or KindRepeating or KindCheck))
        {
            throw new ArgumentException("Choose once, repeating or check for the schedule type.");
        }

        var isCheck = kind == KindCheck;
        var isRepeating = kind == KindRepeating;

        if (Title != null)
        {
            task.Title = Title.Trim();
        }

        var instructions = Instructions?.Trim() ?? (task.IsWatch ? task.Objective : task.Description) ?? string.Empty;
        task.IsWatch = isCheck;
        task.Description = instructions;
        task.Objective = isCheck ? instructions : null;
        task.TaskType = kind == KindOnce ? CalendarTaskType.OneOff : CalendarTaskType.Recurring;

        if (DueDate != null)
        {
            task.DueDate = ParseDate(DueDate, "start date");
        }

        if (DueTime != null)
        {
            task.DueTime = ParseTime(DueTime);
        }

        if (isRepeating)
        {
            var unit = Recurrence ?? task.Recurrence?.ToString() ?? "Daily";
            if (!Enum.TryParse<RecurrenceType>(unit, true, out var recurrence))
            {
                throw new ArgumentException("Choose a repeat unit: Minutely, Hourly, Daily, Weekly or Monthly.");
            }

            task.Recurrence = recurrence;
        }
        else
        {
            task.Recurrence = null;
        }

        var interval = Interval ?? (isCheck ? task.IntervalMinutes ?? 60 : task.RecurrenceInterval);
        task.RecurrenceInterval = isRepeating ? interval : 1;
        task.IntervalMinutes = isCheck ? interval : null;

        var endMode = (EndMode ?? (task.EndAfter.HasValue ? EndAfterRuns : task.EndDate.HasValue ? EndOnDate : EndNever)).Trim().ToLowerInvariant();
        switch (endMode)
        {
            case EndNever:
                task.EndAfter = null;
                task.EndDate = null;
                break;
            case EndAfterRuns:
                task.EndAfter = EndCount ?? task.EndAfter ?? throw new ArgumentException("Say how many runs the schedule ends after.");
                task.EndDate = null;
                break;
            case EndOnDate:
                task.EndAfter = null;
                task.EndDate = EndDate != null ? ParseDate(EndDate, "end date") : task.EndDate ?? throw new ArgumentException("Choose an end date.");
                break;
            default:
                throw new ArgumentException("Choose never, count or date for how the schedule ends.");
        }

        if (TimeZoneId != null)
        {
            task.Schedule.TimeZoneId = TimeZoneId.Trim();
        }

        var canUseWeekdays = isRepeating && task.Recurrence == RecurrenceType.Daily;
        task.Schedule.WeekdaysOnly = canUseWeekdays && (WeekdaysOnly ?? task.Schedule.WeekdaysOnly);

        if (RunWithoutAsking.HasValue)
        {
            task.RunWithoutAsking = RunWithoutAsking.Value;
        }

        if (Notify != null)
        {
            var notify = Notify.Trim().ToLowerInvariant();
            if (notify is not ("changes" or "all" or "failures" or "custom"))
            {
                throw new ArgumentException("Choose changes, all, failures or custom for notifications.");
            }

            task.Schedule.NotificationPolicy = notify;
        }

        if (Missed != null)
        {
            var missed = Missed.Trim().ToLowerInvariant();
            if (missed is not ("run_once" or "skip"))
            {
                throw new ArgumentException("Choose run_once or skip for missed runs.");
            }

            task.Schedule.MissedRunPolicy = missed;
        }

        if (StopCondition != null)
        {
            task.StopCondition = string.IsNullOrWhiteSpace(StopCondition) ? null : StopCondition.Trim();
        }

        if (NotifyCriteria != null)
        {
            task.NotifyCriteria = string.IsNullOrWhiteSpace(NotifyCriteria) ? null : NotifyCriteria.Trim();
        }

        if (Baseline != null)
        {
            task.LastObservation = string.IsNullOrWhiteSpace(Baseline) ? null : Baseline;
        }

        AutomatonDebug.Log($"CalendarTaskDraft.ApplyTo: Exit - taskId={task.Id}, type={task.TaskType}, isWatch={task.IsWatch}, recurrence={task.Recurrence}, interval={interval}");
    }

    /// <summary>
    /// What the editor shows under the form: the schedule in a sentence and the next few runs in
    /// the schedule's own timezone. Throws the validation message when the task cannot run.
    /// </summary>
    public static CalendarTaskPreview Preview(CalendarTask task, DateTime nowUtc)
    {
        if (task == null)
        {
            throw new ArgumentNullException(nameof(task));
        }

        AutomatonDebug.Log($"CalendarTaskDraft.Preview: Entry - taskId={task.Id}");
        CalendarSchedule.Validate(task);
        var summary = CalendarSchedule.Describe(task);
        var initial = CalendarSchedule.InitialNextRunUtc(task, nowUtc);
        if (initial == null)
        {
            return new CalendarTaskPreview(summary, Array.Empty<string>(), "No runs remain for this schedule.");
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(task.Schedule.TimeZoneId);
        var times = new List<string>();
        var next = initial.Value;
        var limit = Math.Min(3, task.EndAfter ?? 3);
        for (var i = 0; i < limit; i++)
        {
            if (!CalendarSchedule.WithinEnd(task, next))
            {
                break;
            }

            times.Add(TimeZoneInfo.ConvertTimeFromUtc(next, zone).ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture));
            var following = CalendarSchedule.NextAfter(task, next);
            if (following == null)
            {
                break;
            }

            next = following.Value;
        }

        AutomatonDebug.Log($"CalendarTaskDraft.Preview: Exit - taskId={task.Id}, next={string.Join("|", times)}");
        return new CalendarTaskPreview(summary, times, null);
    }

    private static DateTime ParseDate(string value, string what)
    {
        if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        throw new ArgumentException($"The {what} must be yyyy-MM-dd.");
    }

    private static string ParseTime(string value)
    {
        if (TimeSpan.TryParseExact(value.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var time))
        {
            return time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        throw new ArgumentException("Time must be HH:mm.");
    }
}

/// <summary>The schedule sentence and the next runs, for the editor's preview line.</summary>
public sealed record CalendarTaskPreview(string Summary, IReadOnlyList<string> NextRuns, string? Note);
