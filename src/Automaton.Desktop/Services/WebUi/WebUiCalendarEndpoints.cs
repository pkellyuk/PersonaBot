using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Http;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// The scheduled tasks on this master, and everything the browser's calendar does with them.
/// </summary>
/// <remarks>
/// <para>
/// This is the desktop Calendar view served to the browser: the same list, month grid, details,
/// run history and editor, answered from the same <see cref="CalendarService"/>. The browser is
/// the operator's own view of the master, so it sees every task the desktop view sees. A task's
/// chat is resolved the way the desktop resolves it - the schedule's target, else the source
/// session mapped to its state id, else the task or watch session - and named from the same
/// thread list the desktop editor offers.
/// </para>
/// <para>
/// Routes, all under <c>/webui/calendar</c>:
/// <list type="bullet">
/// <item><c>GET</c> - the list; <c>GET ?id=</c> - one task; <c>GET ?id=&amp;action=history</c> - its runs.</item>
/// <item><c>GET ?action=meta</c> - the chats and timezones the editor offers; <c>GET ?action=month&amp;from=&amp;to=</c> - how many run on each day.</item>
/// <item><c>POST ?action=create</c>, <c>POST ?id=&amp;action=update</c>, <c>POST ?action=preview</c> with a <see cref="CalendarTaskDraft"/> body.</item>
/// <item><c>POST ?id=&amp;action=pause|resume|run_now|skip_next|stop_run|cancel|delete|move_next</c>.</item>
/// </list>
/// </para>
/// </remarks>
public static class WebUiCalendarEndpoints
{
    private static readonly JsonSerializerOptions BodyOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task HandleAsync(HttpContext context, WebUiFeatures features)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(features);

        var id = context.Request.Query["id"].ToString();
        var action = context.Request.Query["action"].ToString().ToLowerInvariant();

        AutomatonDebug.Log(
            $"WebUiCalendarEndpoints.HandleAsync: Entry - method={context.Request.Method}, id={id}, action={action}");

        var calendar = features.Calendar;
        if (calendar == null)
        {
            AutomatonDebug.Log("WebUiCalendarEndpoints.HandleAsync: Exit - no calendar on this master");
            await WriteJsonAsync(context, new { items = Array.Empty<object>(), available = false });
            return;
        }

        var scope = new ChatScope(calendar);
        var scheduler = features.Scheduler;

        if (HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetAsync(context, scope, scheduler, id, action);
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        switch (action)
        {
            case "create":
                await CreateAsync(context, scope, scheduler);
                return;
            case "preview":
                await PreviewAsync(context, scope, id);
                return;
        }

        var task = await scope.FindAsync(id);
        if (task == null)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.HandleAsync: Exit - asked to {action} task '{id}' which does not exist");
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (action == "update")
        {
            await UpdateAsync(context, scope, scheduler, task);
            return;
        }

        await ActAsync(context, scope, scheduler, task, action);
    }

    // ── reads ──────────────────────────────────────────────────────────

    private static async Task HandleGetAsync(HttpContext context, ChatScope scope, CalendarSchedulerService? scheduler, string id, string action)
    {
        switch (action)
        {
            case "meta":
            {
                var chats = await scope.ChatsAsync();
                await WriteJsonAsync(context, new
                {
                    chats = chats.Select(c => new { id = c.StateId, title = c.Label }).ToList(),
                    timeZones = TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).ToList(),
                    defaultTimeZone = TimeZoneInfo.Local.Id,
                    schedulerRunning = scheduler?.IsRunning ?? false,
                    available = true,
                });
                return;
            }

            case "month":
                await MonthAsync(context, scope);
                return;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            var tasks = await scope.ListAsync();
            var items = new List<object>(tasks.Count);
            foreach (var task in tasks)
            {
                items.Add(await DescribeAsync(task, scope, scheduler));
            }

            AutomatonDebug.Log($"WebUiCalendarEndpoints.HandleGetAsync: {items.Count} scheduled task(s)");
            await WriteJsonAsync(context, new
            {
                items,
                active = tasks.Count(t => t.Status == CalendarTaskStatus.Pending),
                paused = tasks.Count(t => t.Status == CalendarTaskStatus.Paused),
                schedulerRunning = scheduler?.IsRunning ?? false,
                available = true,
            });
            return;
        }

        var found = await scope.FindAsync(id);
        if (found == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (action == "history")
        {
            var runs = await scope.Calendar.ListRunsAsync(found.Id);
            await WriteJsonAsync(context, new { taskId = found.Id, runs = runs.OrderByDescending(r => r.StartedAt).Select(DescribeRun).ToList() });
            return;
        }

        await WriteJsonAsync(context, new { item = await DescribeAsync(found, scope, scheduler) });
    }

    /// <summary>
    /// How many pending tasks fall on each day of a range, for the month grid. Mirrors the
    /// desktop's OccursOn: sub-day schedules and checks count on the day of their next run, date
    /// schedules on every occurrence, one-offs on their date.
    /// </summary>
    private static async Task MonthAsync(HttpContext context, ChatScope scope)
    {
        var from = ParseDateOr(context.Request.Query["from"].ToString(), DateTime.Today.AddDays(-7));
        var to = ParseDateOr(context.Request.Query["to"].ToString(), from.AddDays(41));
        if (to < from)
        {
            (from, to) = (to, from);
        }

        if ((to - from).TotalDays > 62)
        {
            to = from.AddDays(62);
        }

        var tasks = (await scope.ListAsync())
            .Where(t => t.Status == CalendarTaskStatus.Pending)
            .ToList();

        var days = new List<object>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var here = tasks.Where(t => OccursOn(t, day)).Select(t => t.Id).ToList();
            days.Add(new { date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), count = here.Count, taskIds = here });
        }

        AutomatonDebug.Log($"WebUiCalendarEndpoints.MonthAsync: {from:yyyy-MM-dd}..{to:yyyy-MM-dd} over {tasks.Count} pending task(s)");
        await WriteJsonAsync(context, new { from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), days });
    }

    private static bool OccursOn(CalendarTask task, DateTime date)
    {
        try
        {
            if (task.IsWatch || task.Recurrence is RecurrenceType.Minutely or RecurrenceType.Hourly)
            {
                return CalendarSchedule.NextRunUtc(task)?.ToLocalTime().Date == date.Date;
            }

            if (task.TaskType == CalendarTaskType.Recurring)
            {
                return CalendarService.ComputeOccurrences(task, date.Date, date.Date).Count > 0;
            }

            return task.DueDate.Date == date.Date;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.OccursOn: task {task.Id} has an invalid schedule - {ex.Message}");
            return false;
        }
    }

    // ── writes ─────────────────────────────────────────────────────────

    private static async Task CreateAsync(HttpContext context, ChatScope scope, CalendarSchedulerService? scheduler)
    {
        AutomatonDebug.Log("WebUiCalendarEndpoints.CreateAsync: Entry");
        var draft = await ReadDraftAsync(context);
        if (draft == null)
        {
            await WriteRefusalAsync(context, "The schedule could not be read.");
            return;
        }

        try
        {
            var chat = await scope.ChatAsync(draft.ConversationId)
                ?? throw new ArgumentException("Choose a chat for the task to run in.");

            var task = new CalendarTask();
            draft.ApplyTo(task);
            task.Schedule.TargetSessionId = chat.StateId;
            task.SourceSessionId = chat.StateId;

            CalendarSchedule.Validate(task);
            task.NextRunAt = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
            await scope.Calendar.CreateTaskAsync(task);

            AutomatonDebug.Log($"WebUiCalendarEndpoints.CreateAsync: Exit - created {task.Id} in {chat.StateId} next={task.NextRunAt:O}");
            await WriteJsonAsync(context, new { ok = true, item = await DescribeAsync(task, scope, scheduler) });
        }
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.CreateAsync: Exit - rejected: {ex.Message}");
            await WriteRefusalAsync(context, ex.Message);
        }
    }

    private static async Task UpdateAsync(HttpContext context, ChatScope scope, CalendarSchedulerService? scheduler, CalendarTask existing)
    {
        AutomatonDebug.Log($"WebUiCalendarEndpoints.UpdateAsync: Entry - task={existing.Id}");
        var draft = await ReadDraftAsync(context);
        if (draft == null)
        {
            await WriteRefusalAsync(context, "The schedule could not be read.");
            return;
        }

        try
        {
            var task = JsonSerializer.Deserialize<CalendarTask>(JsonSerializer.Serialize(existing)) ?? existing;
            draft.ApplyTo(task);

            // The chat only moves when the editor named a different one; a draft
            // that left it alone keeps whatever the task already resolved to.
            var current = scope.ResolveTarget(existing);
            if (!string.IsNullOrWhiteSpace(draft.ConversationId) && !string.Equals(draft.ConversationId, current, StringComparison.Ordinal))
            {
                var chat = await scope.ChatAsync(draft.ConversationId)
                    ?? throw new ArgumentException("Choose a chat for the task to run in.");
                task.Schedule.TargetSessionId = chat.StateId;
                task.SourceSessionId = chat.StateId;
            }
            else if (string.IsNullOrWhiteSpace(task.Schedule.TargetSessionId) && !string.IsNullOrWhiteSpace(current))
            {
                task.Schedule.TargetSessionId = current;
            }

            CalendarSchedule.Validate(task);
            await scope.Calendar.SaveDefinitionAsync(task);

            var saved = await scope.Calendar.GetTaskAsync(task.Id) ?? task;
            AutomatonDebug.Log($"WebUiCalendarEndpoints.UpdateAsync: Exit - saved {task.Id} next={saved.NextRunAt:O}");
            await WriteJsonAsync(context, new { ok = true, item = await DescribeAsync(saved, scope, scheduler) });
        }
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.UpdateAsync: Exit - rejected: {ex.Message}");
            await WriteRefusalAsync(context, ex.Message);
        }
    }

    /// <summary>The editor's preview line: what the draft means and when it would next run.</summary>
    private static async Task PreviewAsync(HttpContext context, ChatScope scope, string id)
    {
        var draft = await ReadDraftAsync(context);
        if (draft == null)
        {
            await WriteRefusalAsync(context, "The schedule could not be read.");
            return;
        }

        try
        {
            CalendarTask task;
            if (string.IsNullOrWhiteSpace(id))
            {
                task = new CalendarTask();
            }
            else
            {
                var existing = await scope.FindAsync(id);
                task = existing == null
                    ? new CalendarTask()
                    : JsonSerializer.Deserialize<CalendarTask>(JsonSerializer.Serialize(existing)) ?? new CalendarTask();
            }

            draft.ApplyTo(task);
            task.Schedule.TargetSessionId ??= "preview";
            var preview = CalendarTaskDraft.Preview(task, DateTime.UtcNow);
            await WriteJsonAsync(context, new { ok = true, summary = preview.Summary, nextRuns = preview.NextRuns, note = preview.Note });
        }
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            await WriteJsonAsync(context, new { ok = false, error = ex.Message });
        }
    }

    private static async Task ActAsync(HttpContext context, ChatScope scope, CalendarSchedulerService? scheduler, CalendarTask task, string action)
    {
        AutomatonDebug.Log($"WebUiCalendarEndpoints.ActAsync: Entry - task={task.Id}, action={action}");
        var calendar = scope.Calendar;
        string? refusal = null;

        try
        {
            switch (action)
            {
                case "pause":
                    if (task.Status != CalendarTaskStatus.Pending)
                    {
                        refusal = "Only a pending schedule can be paused.";
                        break;
                    }

                    await calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Paused);
                    break;

                case "resume":
                    await calendar.ResumeAsync(task.Id);
                    break;

                case "skip_next":
                    await calendar.SkipNextAsync(task.Id);
                    break;

                case "move_next":
                    refusal = await MoveNextAsync(context, calendar, task);
                    break;

                case "run_now":
                    if (scheduler == null)
                    {
                        refusal = "The scheduler is not running on this master.";
                        break;
                    }

                    if (task.Status != CalendarTaskStatus.Pending)
                    {
                        refusal = "Only a pending schedule can be run now. Resume it first.";
                        break;
                    }

                    if (!await scheduler.RunNowAsync(task.Id))
                    {
                        refusal = "That task is already running.";
                    }

                    break;

                case "stop_run":
                    if (scheduler == null)
                    {
                        refusal = "The scheduler is not running on this master.";
                        break;
                    }

                    scheduler.StopRun(task.Id);
                    break;

                case "cancel":
                    await calendar.SetStatusAsync(task.Id, CalendarTaskStatus.Cancelled);
                    break;

                case "delete":
                    await calendar.DeleteTaskAsync(task.Id);
                    break;

                default:
                    AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.ActAsync: Exit - unknown action '{action}'");
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
            }
        }
        catch (ArgumentException ex)
        {
            refusal = ex.Message;
        }

        var current = await calendar.GetTaskAsync(task.Id);
        AutomatonDebug.Log($"WebUiCalendarEndpoints.ActAsync: Exit - task={task.Id}, action={action}, refusal={refusal ?? "none"}, status={current?.Status}");

        await WriteJsonAsync(context, new
        {
            ok = refusal == null,
            error = refusal,
            item = current == null ? null : await DescribeAsync(current, scope, scheduler),
        });
    }

    /// <summary>Moves only the next run, read as a date and time in the schedule's timezone.</summary>
    private static async Task<string?> MoveNextAsync(HttpContext context, CalendarService calendar, CalendarTask task)
    {
        var body = await ReadBodyAsync(context);
        var date = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("date", out var d) ? d.GetString() : null;
        var time = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("time", out var t) ? t.GetString() : null;

        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || !TimeSpan.TryParseExact(time, @"hh\:mm", CultureInfo.InvariantCulture, out var clock))
        {
            return "Choose a date and time.";
        }

        var utc = CalendarSchedule.ToUtc(day.Date.Add(clock), task.Schedule.TimeZoneId);
        if (utc <= DateTime.UtcNow)
        {
            return "Choose a future time.";
        }

        await calendar.SetNextAsync(task.Id, utc);
        return null;
    }

    // ── shapes ─────────────────────────────────────────────────────────

    private static async Task<object> DescribeAsync(CalendarTask task, ChatScope scope, CalendarSchedulerService? scheduler)
    {
        CalendarRun? last = null;
        try
        {
            last = (await scope.Calendar.ListRunsAsync(task.Id)).OrderByDescending(r => r.StartedAt).FirstOrDefault();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.DescribeAsync: could not read runs for {task.Id} - {ex.Message}");
        }

        DateTime? next = null;
        string schedule;
        try
        {
            next = CalendarSchedule.NextRunUtc(task);
            schedule = CalendarSchedule.Describe(task);
        }
        catch (Exception ex)
        {
            schedule = $"Invalid schedule: {ex.Message}";
        }

        var target = scope.ResolveTarget(task);
        var chatTitle = await scope.TitleAsync(target);

        return new
        {
            id = task.Id,
            title = task.Title,
            instructions = task.IsWatch ? task.Objective : task.Description,
            isWatch = task.IsWatch,
            kind = task.IsWatch ? CalendarTaskDraft.KindCheck : task.TaskType == CalendarTaskType.Recurring ? CalendarTaskDraft.KindRepeating : CalendarTaskDraft.KindOnce,
            schedule,
            status = task.Status.ToString(),
            running = scheduler?.IsTaskRunning(task.Id) ?? task.IsClaimed,
            claimed = task.IsClaimed,
            nextRunAt = next?.ToString("O"),
            lastRunAt = task.LastRunAt?.ToString("O"),
            lastRunError = task.LastRunError,
            runCount = task.RunCount,
            conversationId = target ?? string.Empty,
            conversationTitle = chatTitle,
            lastOutcome = last?.Outcome,
            lastSummary = Clip(last?.Summary, 400),

            // Everything the editor needs to load the task back into the form.
            dueDate = task.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            dueTime = task.DueTime,
            timeZoneId = task.Schedule.TimeZoneId,
            recurrence = task.Recurrence?.ToString(),
            interval = task.IsWatch ? task.IntervalMinutes ?? 60 : task.RecurrenceInterval,
            weekdaysOnly = task.Schedule.WeekdaysOnly,
            runWithoutAsking = task.RunWithoutAsking,
            endMode = task.EndAfter.HasValue ? CalendarTaskDraft.EndAfterRuns : task.EndDate.HasValue ? CalendarTaskDraft.EndOnDate : CalendarTaskDraft.EndNever,
            endCount = task.EndAfter,
            endDate = task.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            stopCondition = task.StopCondition,
            notify = task.Schedule.NotificationPolicy,
            notifyCriteria = task.NotifyCriteria,
            missed = task.Schedule.MissedRunPolicy,
            baseline = task.LastObservation,
        };
    }

    private static object DescribeRun(CalendarRun run) => new
    {
        id = run.Id,
        sessionId = run.SessionId,
        scheduledAt = run.ScheduledAt.ToString("O"),
        startedAt = run.StartedAt.ToString("O"),
        finishedAt = run.FinishedAt?.ToString("O"),
        outcome = run.Outcome,
        summary = run.Summary,
        duration = run.DurationText,
    };

    // ── plumbing ───────────────────────────────────────────────────────

    /// <summary>
    /// The chats a task can run in, and how a task is tied to one of them. The thread list is
    /// read once per request; naming a task's chat is a lookup in it.
    /// </summary>
    private sealed class ChatScope
    {
        private List<CalendarThreadChoice>? _chats;

        public ChatScope(CalendarService calendar)
        {
            Calendar = calendar;
        }

        public CalendarService Calendar { get; }

        public async Task<List<CalendarThreadChoice>> ChatsAsync()
        {
            return _chats ??= await Calendar.ListThreadsAsync();
        }

        public async Task<CalendarThreadChoice?> ChatAsync(string? stateId)
        {
            if (string.IsNullOrWhiteSpace(stateId))
            {
                return null;
            }

            var chats = await ChatsAsync();
            return chats.FirstOrDefault(c => string.Equals(c.StateId, stateId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The chat's label, or the state id itself when it is not a listed thread.</summary>
        public async Task<string> TitleAsync(string? stateId)
        {
            if (string.IsNullOrWhiteSpace(stateId))
            {
                return "No chat";
            }

            var chat = await ChatAsync(stateId);
            return chat?.Label ?? stateId;
        }

        public Task<List<CalendarTask>> ListAsync() => Calendar.ListAllAsync();

        public async Task<CalendarTask?> FindAsync(string taskId)
        {
            if (string.IsNullOrWhiteSpace(taskId))
            {
                return null;
            }

            return await Calendar.GetTaskAsync(taskId);
        }

        /// <summary>The desktop Calendar view's own resolution of which chat a task runs in.</summary>
        public string? ResolveTarget(CalendarTask task)
        {
            return task.Schedule.TargetSessionId
                ?? Calendar.ResolveStateId(task.SourceSessionId)
                ?? task.TaskSessionId
                ?? task.WatchSessionId;
        }
    }

    private static async Task<CalendarTaskDraft?> ReadDraftAsync(HttpContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            return string.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize<CalendarTaskDraft>(body, BodyOptions);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"WebUiCalendarEndpoints.ReadDraftAsync: body was not a schedule - {ex.Message}");
            return null;
        }
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            return string.IsNullOrWhiteSpace(body) ? default : JsonDocument.Parse(body).RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static DateTime ParseDateOr(string? value, DateTime fallback)
    {
        return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : fallback;
    }

    private static string? Clip(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text;
        }

        return text[..max] + "…";
    }

    private static async Task WriteRefusalAsync(HttpContext context, string error)
    {
        await WriteJsonAsync(context, new { ok = false, error });
    }

    private static async Task WriteJsonAsync(HttpContext context, object payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
