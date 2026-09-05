using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// The LLM's single entry point to the calendar: schedule work in an existing chat thread and
/// manage it afterwards. Shares <see cref="CalendarSchedule"/> and <see cref="CalendarService"/>
/// with the UI so both see identical validation and next-run times.
/// </summary>
public class CalendarControlTool : BaseTool<CalendarControlToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private static readonly Regex OffsetSuffix = new(@"[+-]\d{2}:\d{2}$", RegexOptions.Compiled);

    private readonly CalendarService _calendar;
    private readonly IServiceProvider? _services;

    public CalendarControlTool(CalendarService calendarService, IServiceProvider? services = null)
    {
        _calendar = calendarService ?? throw new ArgumentNullException(nameof(calendarService));
        _services = services;
    }

    public override string Id => "calendar_control";

    public override string Description =>
        "Schedule assistant tasks in existing chat threads and manage them. The current chat is the default target. " +
        "Operations: create, list, get, update, delete, complete, cancel, pause, resume, skip_next, run_now, stop_run, history, threads. " +
        "Create requires title, description (the execution instructions), dueDate yyyy-MM-dd and dueTime HH:mm; " +
        "taskType defaults to one_off. Repeating tasks use taskType=recurring, recurrence=minutely|hourly|daily|weekly|monthly and recurrenceInterval>=1. " +
        "For periodic checks use isWatch=true, objective and intervalMinutes. " +
        "Set targetSessionId to a persistent state ID from threads; otherwise the current conversation is used. " +
        "Optional timeZoneId, weekdaysOnly (daily schedules), endAfter, endDate, notificationPolicy=changes|all|failures|custom, " +
        "notifyCriteria, stopCondition, missedRunPolicy=run_once|skip. Defaults: local timezone, changes only, run missed work once. " +
        "The scheduler records success and finishes one-off tasks; do not rely on the executing LLM to mark success. " +
        "Update only supplied fields. clearEnd=true removes end constraints; nextRunAt is an ISO timestamp with offset to move just the next run. " +
        "Failures pause the schedule and surface in the inbox. Use get/history to inspect results. List returns schedules, not unlimited expanded occurrences.";

    public override JsonSchema Parameters { get; } = CreateSchema(new Dictionary<string, JsonSchemaProperty>
    {
        ["operation"] = Property("string", "Operation.", new() { "create", "list", "get", "update", "delete", "complete", "cancel", "pause", "resume", "skip_next", "run_now", "stop_run", "history", "threads" }),
        ["taskId"] = Property("string", "Task ID for an existing task."),
        ["title"] = Property("string", "Short title."),
        ["description"] = Property("string", "Instructions the scheduled assistant executes."),
        ["taskType"] = Property("string", "Schedule type.", new() { "one_off", "recurring" }),
        ["dueDate"] = Property("string", "Start date yyyy-MM-dd."),
        ["dueTime"] = Property("string", "Time HH:mm in the schedule timezone."),
        ["recurrence"] = Property("string", "Repeat unit.", new() { "minutely", "hourly", "daily", "weekly", "monthly" }),
        ["recurrenceInterval"] = new() { Type = "integer", Minimum = 1, Description = "Number of repeat units." },
        ["weekdaysOnly"] = Property("boolean", "Only Monday-Friday, for daily repeating schedules."),
        ["endAfter"] = new() { Type = "integer", Minimum = 1, Description = "Stop after this many runs." },
        ["endDate"] = Property("string", "Last allowed date yyyy-MM-dd."),
        ["clearEnd"] = Property("boolean", "Remove both end constraints."),
        ["targetSessionId"] = Property("string", "Persistent chat state ID. Defaults to this chat on create."),
        ["sourceSessionId"] = Property("string", "Originating chat, for compatibility. Prefer targetSessionId."),
        ["timeZoneId"] = Property("string", "Timezone ID, e.g. Europe/London."),
        ["notificationPolicy"] = Property("string", "When to notify.", new() { "changes", "all", "failures", "custom" }),
        ["missedRunPolicy"] = Property("string", "After downtime, run once or skip missed work.", new() { "run_once", "skip" }),
        ["nextRunAt"] = Property("string", "Move the next run only; ISO timestamp with offset or Z."),
        ["isWatch"] = Property("boolean", "Periodic check using objective and intervalMinutes."),
        ["objective"] = Property("string", "What to check."),
        ["intervalMinutes"] = new() { Type = "integer", Minimum = 1, Description = "Minutes between checks." },
        ["notifyCriteria"] = Property("string", "What changes deserve an inbox alert."),
        ["stopCondition"] = Property("string", "Natural-language condition for completing the schedule."),
        ["lastObservation"] = Property("string", "Latest observation, used as a baseline."),
        ["tags"] = new() { Type = "array", Items = new JsonSchema { Type = "string" }, Description = "Task labels." },
        ["from"] = Property("string", "Filter by next run, from yyyy-MM-dd."),
        ["to"] = Property("string", "Filter by next run, through yyyy-MM-dd."),
        ["status"] = Property("string", "Filter pending, paused, completed or cancelled."),
        ["occurrenceDate"] = Property("string", "Complete a particular recurring occurrence yyyy-MM-dd.")
    }, new() { "operation" });

    protected override async Task<ToolResult> ExecuteInternalAsync(CalendarControlToolParameters p, ToolContext context)
    {
        if (p == null)
        {
            throw new ArgumentNullException(nameof(p));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"CalendarControlTool.ExecuteInternalAsync: Entry - operation={p.Operation}, taskId={p.TaskId}, session={context.SessionId}");

        ToolResult result;
        switch (p.Operation)
        {
            case "threads":
                result = Result("Available chats", await _calendar.ListThreadsAsync().ConfigureAwait(false));
                break;
            case "list":
                result = await ListAsync(p).ConfigureAwait(false);
                break;
            case "create":
                result = await CreateAsync(p, context).ConfigureAwait(false);
                break;
            default:
                result = await ManageAsync(p).ConfigureAwait(false);
                break;
        }

        AutomatonDebug.Log($"CalendarControlTool.ExecuteInternalAsync: Exit - operation={p.Operation} title={result.Title}");
        return result;
    }

    private async Task<ToolResult> ListAsync(CalendarControlToolParameters p)
    {
        AutomatonDebug.Log($"CalendarControlTool.ListAsync: Entry - status={p.Status}, taskType={p.TaskType}, from={p.From}, to={p.To}");
        var tasks = (await _calendar.ListAllAsync().ConfigureAwait(false)).AsEnumerable();
        if (p.Status != null)
        {
            tasks = tasks.Where(t => t.Status.ToString().Equals(p.Status, StringComparison.OrdinalIgnoreCase));
        }

        if (p.TaskType != null)
        {
            var type = ParseTaskType(p.TaskType);
            tasks = tasks.Where(t => t.TaskType == type);
        }

        if (p.From != null)
        {
            var from = Date(p.From);
            tasks = tasks.Where(t => SafeNext(t)?.Date >= from);
        }

        if (p.To != null)
        {
            var to = Date(p.To);
            tasks = tasks.Where(t => SafeNext(t)?.Date <= to);
        }

        var snapshots = tasks.Select(Snapshot).ToList();
        AutomatonDebug.Log($"CalendarControlTool.ListAsync: Exit - {snapshots.Count} schedules");
        return Result("Calendar schedules", snapshots);
    }

    private async Task<ToolResult> CreateAsync(CalendarControlToolParameters p, ToolContext context)
    {
        AutomatonDebug.Log($"CalendarControlTool.CreateAsync: Entry - title={p.Title}, isWatch={p.IsWatch}, target={p.TargetSessionId}");
        var task = new CalendarTask();
        Apply(task, p);

        var requestedTarget = p.TargetSessionId ?? p.SourceSessionId ?? context.SessionId;
        var target = _calendar.ResolveStateId(requestedTarget);
        if (target == null)
        {
            throw new ArgumentException("Could not find the target chat. Use threads to select a saved conversation.");
        }

        task.Schedule.TargetSessionId = target;
        task.SourceSessionId = target;

        if (!task.IsWatch && (p.DueDate == null || p.DueTime == null))
        {
            throw new ArgumentException("dueDate and dueTime are required.");
        }

        CalendarSchedule.Validate(task);
        task.NextRunAt = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
        await _calendar.CreateTaskAsync(task).ConfigureAwait(false);
        AutomatonDebug.Log($"CalendarControlTool.CreateAsync: Exit - id={task.Id} target={target} nextRunAt={task.NextRunAt:O}");
        return TaskResult("Scheduled", task);
    }

    private async Task<ToolResult> ManageAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.TaskId))
        {
            throw new ArgumentException("taskId is required.");
        }

        AutomatonDebug.Log($"CalendarControlTool.ManageAsync: Entry - operation={p.Operation}, taskId={p.TaskId}");
        var existing = await _calendar.GetTaskAsync(p.TaskId).ConfigureAwait(false);
        if (existing == null)
        {
            throw new ArgumentException("Task not found.");
        }

        switch (p.Operation)
        {
            case "get":
                return TaskResult("Task", existing);
            case "history":
                return Result("Run history", await _calendar.ListRunsAsync(existing.Id).ConfigureAwait(false));
            case "update":
                Apply(existing, p);
                var scheduleChanged = p.DueDate != null || p.DueTime != null || p.Recurrence != null || p.RecurrenceInterval != null ||
                    p.IntervalMinutes != null || p.TimeZoneId != null || p.WeekdaysOnly != null || p.TaskType != null || p.IsWatch != null;
                await _calendar.SaveDefinitionAsync(existing, scheduleChanged).ConfigureAwait(false);
                break;
            case "delete":
                await _calendar.DeleteTaskAsync(existing.Id).ConfigureAwait(false);
                AutomatonDebug.Log($"CalendarControlTool.ManageAsync: Exit - deleted {existing.Id}");
                return Result("Task deleted", new { taskId = existing.Id });
            case "complete":
                await _calendar.CompleteTaskAsync(existing.Id, p.OccurrenceDate == null ? null : Date(p.OccurrenceDate)).ConfigureAwait(false);
                CalendarService.RaiseChanged();
                break;
            case "cancel":
                await _calendar.SetStatusAsync(existing.Id, CalendarTaskStatus.Cancelled).ConfigureAwait(false);
                break;
            case "pause":
                await _calendar.SetStatusAsync(existing.Id, CalendarTaskStatus.Paused).ConfigureAwait(false);
                break;
            case "resume":
                if (existing.Status != CalendarTaskStatus.Paused)
                {
                    throw new ArgumentException("Only paused schedules can be resumed.");
                }

                await _calendar.SetStatusAsync(existing.Id, CalendarTaskStatus.Pending).ConfigureAwait(false);
                await _calendar.SetNextAsync(existing.Id, CalendarSchedule.NextAfter(existing, DateTime.UtcNow) ?? DateTime.UtcNow).ConfigureAwait(false);
                break;
            case "skip_next":
                await _calendar.SkipNextAsync(existing.Id).ConfigureAwait(false);
                break;
            case "run_now":
                var scheduler = Scheduler();
                if (scheduler == null || !await scheduler.RunNowAsync(existing.Id).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Scheduler unavailable or the task is already running.");
                }

                break;
            case "stop_run":
                Scheduler()?.StopRun(existing.Id);
                break;
            default:
                throw new ArgumentException("Unknown operation.");
        }

        var updated = await _calendar.GetTaskAsync(existing.Id).ConfigureAwait(false) ?? existing;
        AutomatonDebug.Log($"CalendarControlTool.ManageAsync: Exit - operation={p.Operation} taskId={updated.Id} status={updated.Status} nextRunAt={updated.NextRunAt:O}");
        return TaskResult("Task updated", updated);
    }

    private CalendarSchedulerService? Scheduler()
    {
        return _services?.GetService(typeof(CalendarSchedulerService)) as CalendarSchedulerService;
    }

    /// <summary>Copies every supplied parameter onto the task; unsupplied ones are left alone.</summary>
    private void Apply(CalendarTask task, CalendarControlToolParameters p)
    {
        if (p.Title != null)
        {
            task.Title = p.Title;
        }

        if (p.Description != null)
        {
            task.Description = p.Description;
        }

        if (p.TaskType != null)
        {
            task.TaskType = ParseTaskType(p.TaskType);
        }

        if (p.DueDate != null)
        {
            task.DueDate = Date(p.DueDate);
        }

        if (p.DueTime != null)
        {
            task.DueTime = p.DueTime;
        }

        if (p.Recurrence != null)
        {
            task.Recurrence = Enum.Parse<RecurrenceType>(p.Recurrence, true);
        }

        if (p.RecurrenceInterval.HasValue)
        {
            task.RecurrenceInterval = p.RecurrenceInterval.Value;
        }

        if (p.ClearEnd == true)
        {
            task.EndAfter = null;
            task.EndDate = null;
        }

        if (p.EndAfter.HasValue)
        {
            task.EndAfter = p.EndAfter;
        }

        if (p.EndDate != null)
        {
            task.EndDate = Date(p.EndDate);
        }

        if (p.Tags != null)
        {
            task.Tags = p.Tags;
        }

        if (p.IsWatch.HasValue)
        {
            task.IsWatch = p.IsWatch.Value;
        }

        if (p.Objective != null)
        {
            task.Objective = p.Objective;
        }

        if (p.IntervalMinutes.HasValue)
        {
            task.IntervalMinutes = p.IntervalMinutes;
        }

        if (p.NotifyCriteria != null)
        {
            task.NotifyCriteria = p.NotifyCriteria;
        }

        if (p.StopCondition != null)
        {
            task.StopCondition = p.StopCondition;
        }

        if (p.LastObservation != null)
        {
            task.LastObservation = p.LastObservation;
        }

        if (p.TargetSessionId != null)
        {
            var resolved = _calendar.ResolveStateId(p.TargetSessionId);
            if (resolved == null)
            {
                throw new ArgumentException("Target chat not found.");
            }

            task.Schedule.TargetSessionId = resolved;
        }

        if (p.TimeZoneId != null)
        {
            task.Schedule.TimeZoneId = p.TimeZoneId;
        }

        if (p.WeekdaysOnly.HasValue)
        {
            task.Schedule.WeekdaysOnly = p.WeekdaysOnly.Value;
        }

        if (p.NotificationPolicy != null)
        {
            task.Schedule.NotificationPolicy = p.NotificationPolicy;
        }

        if (p.MissedRunPolicy != null)
        {
            task.Schedule.MissedRunPolicy = p.MissedRunPolicy;
        }

        if (p.NextRunAt != null)
        {
            var hasOffset = p.NextRunAt.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || OffsetSuffix.IsMatch(p.NextRunAt);
            if (!hasOffset)
            {
                throw new ArgumentException("nextRunAt must include a timezone offset.");
            }

            task.NextRunAt = DateTimeOffset.Parse(p.NextRunAt, CultureInfo.InvariantCulture).UtcDateTime;
        }
    }

    private static CalendarTaskType ParseTaskType(string value)
    {
        return value switch
        {
            "one_off" => CalendarTaskType.OneOff,
            "recurring" => CalendarTaskType.Recurring,
            _ => throw new ArgumentException("Unknown taskType.")
        };
    }

    private static DateTime Date(string value)
    {
        return DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static DateTime? SafeNext(CalendarTask task)
    {
        try
        {
            return CalendarSchedule.NextRunUtc(task);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"CalendarControlTool.SafeNext: task {task.Id} has an invalid schedule: {ex.Message}");
            return null;
        }
    }

    private static object Snapshot(CalendarTask task)
    {
        return new { task, scheduleSummary = CalendarSchedule.Describe(task), nextRunAt = SafeNext(task) };
    }

    private static ToolResult TaskResult(string title, CalendarTask task)
    {
        return new ToolResult
        {
            Title = $"{title}: {task.Title}",
            Output = JsonSerializer.Serialize(Snapshot(task), JsonOptions),
            Metadata = new()
            {
                ["calendarTaskId"] = task.Id,
                ["taskId"] = task.Id,
                ["targetSessionId"] = task.Schedule.TargetSessionId ?? string.Empty,
                ["scheduleSummary"] = CalendarSchedule.Describe(task)
            }
        };
    }

    private static ToolResult Result(string title, object value)
    {
        return new ToolResult { Title = title, Output = JsonSerializer.Serialize(value, JsonOptions) };
    }
}
