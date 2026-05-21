using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Single unified calendar tool with an operation parameter for full CRUD control.
/// Operations: create, list, update, delete, complete, cancel.
/// </summary>
public class CalendarControlTool : BaseTool<CalendarControlToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly CalendarService _calendarService;

    public CalendarControlTool(CalendarService calendarService)
    {
        _calendarService = calendarService;
    }

    public override string Id => "calendar_control";

    public override string Description =>
        "Single tool for full calendar task management. Supports one-off tasks, recurring tasks, and AI-managed 'watches'. " +
        "Operations: create, list, update, delete, complete, cancel. " +
        "For 'create' (non-watch), ALL of these are required: taskType (one_off|recurring), title, description, " +
        "dueDate (yyyy-MM-dd), dueTime (HH:mm); for recurring tasks recurrence (daily|weekly|monthly) is also required. " +
        "Optionally provide endAfter (int), endDate (yyyy-MM-dd), tags (string[]). " +
        "For 'list', optionally provide from, to (yyyy-MM-dd), status (pending|completed|cancelled), " +
        "and taskType filter. " +
        "For 'update', provide taskId and any fields to change. " +
        "For 'delete', 'complete', or 'cancel', provide taskId. " +
        "For 'complete' on a recurring task, also provide occurrenceDate (yyyy-MM-dd). " +
        "WATCHES: to schedule a recurring autonomous check (e.g. 'check this order every 4h and alert me on a state change'), " +
        "create with isWatch=true, an objective (what to check + what completing looks like), intervalMinutes (e.g. 240 for 4h), " +
        "notifyCriteria (when to raise an inbox alert), and stopCondition (when to stop, in plain language). " +
        "sourceSessionId defaults to the current conversation so the watch can pull deeper context later. " +
        "Optionally seed lastObservation with the current state you just checked, so the first scheduled run has a baseline to compare against. " +
        "The watch runs headlessly on its interval; it should read freely but broadcast an inbox alert before any state-changing action.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["operation"] = Property("string", "Calendar operation to perform.",
                new List<string> { "create", "list", "update", "delete", "complete", "cancel" }),

            // ── create / update ──
            ["taskType"] = Property("string", "Task type: 'one_off' for single tasks, 'recurring' for repeating tasks.",
                new List<string> { "one_off", "recurring" }),
            ["title"] = Property("string", "Task title. Required for create."),
            ["description"] = Property("string", "Task description. Required for create (non-watch)."),
            ["dueDate"] = Property("string", "Due date in ISO 8601 format (yyyy-MM-dd). For recurring tasks, the first occurrence date. Required for create (non-watch)."),
            ["dueTime"] = Property("string", "Time in HH:mm format. Required for create (non-watch)."),
            ["recurrence"] = Property("string", "Recurrence rule: 'daily', 'weekly', or 'monthly'. Required when taskType=recurring.",
                new List<string> { "daily", "weekly", "monthly" }),
            ["endAfter"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Maximum number of occurrences for a recurring task.",
                Minimum = 1
            },
            ["endDate"] = Property("string", "Hard end date for a recurring task (yyyy-MM-dd)."),
            ["tags"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional tags for the task.",
                Items = new JsonSchema { Type = "string" }
            },

            // ── update / delete / complete / cancel ──
            ["taskId"] = Property("string", "The ID of the task to update, delete, complete, or cancel."),

            // ── complete (recurring occurrence) ──
            ["occurrenceDate"] = Property("string", "For recurring tasks, the specific occurrence date to complete (yyyy-MM-dd)."),

            // ── list filters ──
            ["from"] = Property("string", "Filter tasks from this date (yyyy-MM-dd). Only used with 'list' operation."),
            ["to"] = Property("string", "Filter tasks up to this date (yyyy-MM-dd). Only used with 'list' operation."),
            ["status"] = Property("string", "Filter by status: 'pending', 'completed', or 'cancelled'. Only used with 'list' operation.",
                new List<string> { "pending", "completed", "cancelled" }),

            // ── watch fields ──
            ["isWatch"] = Property("boolean", "Set true to create an AI-managed watch that the scheduler fires on an interval."),
            ["sourceSessionId"] = Property("string", "The originating conversation for a watch's context. Defaults to the current conversation when omitted."),
            ["objective"] = Property("string", "What the watch is trying to accomplish — the instruction the executing AI follows each fire."),
            ["intervalMinutes"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Watch fire interval in minutes (e.g. 240 = every 4 hours).",
                Minimum = 1
            },
            ["notifyCriteria"] = Property("string", "Natural-language condition that, when met, should raise an inbox alert."),
            ["stopCondition"] = Property("string", "Natural-language condition that, when met, should stop the watch (mark it complete)."),
            ["lastObservation"] = Property("string", "Snapshot of the current observed state. Seed at create time for a baseline; the running watch updates it each fire.")
        },
        new List<string> { "operation" });

    protected override async Task<ToolResult> ExecuteInternalAsync(
        CalendarControlToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"CalendarControlTool.ExecuteInternalAsync: operation={parameters.Operation}");

        return parameters.Operation switch
        {
            "create" => await CreateAsync(parameters, context),
            "list" => await ListAsync(parameters),
            "update" => await UpdateAsync(parameters),
            "delete" => await DeleteAsync(parameters),
            "complete" => await CompleteAsync(parameters),
            "cancel" => await CancelAsync(parameters),
            _ => throw new ArgumentException($"Unknown operation: {parameters.Operation}")
        };
    }

    private async Task<ToolResult> CreateAsync(CalendarControlToolParameters p, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(p.Title))
            throw new ArgumentException("title is required for create");

        var isWatch = p.IsWatch == true;

        // Ordinary tasks must be fully specified. Watches schedule by interval and have their
        // own required set (objective, intervalMinutes) validated below.
        if (!isWatch)
        {
            if (string.IsNullOrWhiteSpace(p.Description))
                throw new ArgumentException("description is required for create");
            if (string.IsNullOrWhiteSpace(p.DueDate))
                throw new ArgumentException("dueDate is required for create");
            if (string.IsNullOrWhiteSpace(p.DueTime))
                throw new ArgumentException("dueTime (HH:mm) is required for create");
            if (p.TaskType == "recurring" && string.IsNullOrWhiteSpace(p.Recurrence))
                throw new ArgumentException("recurrence (daily|weekly|monthly) is required for a recurring task");
        }

        var taskType = p.TaskType == "recurring"
            ? CalendarTaskType.Recurring
            : CalendarTaskType.OneOff;

        CalendarTask task = new()
        {
            TaskType = taskType,
            Title = p.Title,
            Description = p.Description,
            DueDate = !string.IsNullOrWhiteSpace(p.DueDate) ? DateTime.Parse(p.DueDate) : DateTime.Today,
            DueTime = p.DueTime,
            Tags = p.Tags ?? new(),
            SourceSessionId = !string.IsNullOrWhiteSpace(p.SourceSessionId)
                ? p.SourceSessionId
                : (string.IsNullOrWhiteSpace(context.SessionId) ? null : context.SessionId)
        };

        if (taskType == CalendarTaskType.Recurring)
        {
            if (!string.IsNullOrWhiteSpace(p.Recurrence))
                task.Recurrence = Enum.Parse<RecurrenceType>(p.Recurrence, ignoreCase: true);
            task.EndAfter = p.EndAfter;
            if (!string.IsNullOrWhiteSpace(p.EndDate))
                task.EndDate = DateTime.Parse(p.EndDate);
        }

        if (isWatch)
        {
            if (string.IsNullOrWhiteSpace(p.Objective))
                throw new ArgumentException("objective is required when isWatch=true");
            if (!p.IntervalMinutes.HasValue || p.IntervalMinutes.Value < 1)
                throw new ArgumentException("intervalMinutes (>= 1) is required when isWatch=true");

            task.IsWatch = true;
            task.Objective = p.Objective;
            task.IntervalMinutes = p.IntervalMinutes;
            task.NotifyCriteria = p.NotifyCriteria;
            task.StopCondition = p.StopCondition;
            task.LastObservation = p.LastObservation;
            task.EndAfter = p.EndAfter;
            if (!string.IsNullOrWhiteSpace(p.EndDate))
                task.EndDate = DateTime.Parse(p.EndDate);

            // First fire happens one interval from now, so we don't immediately re-check
            // state the AI just observed when creating the watch.
            task.NextRunAt = DateTime.UtcNow.AddMinutes(p.IntervalMinutes.Value);

            // Seed the dedicated child conversation this watch's checks execute against,
            // capturing the creating context's working directory/project. It is never
            // registered in the project thread tree, so it stays out of the chat tree
            // and surfaces only in the calendar.
            task.WatchSessionId = await SeedWatchSessionAsync(task, context);
        }

        var created = await _calendarService.CreateTaskAsync(task);

        return new ToolResult
        {
            Title = $"Task created: {created.Title}",
            Output = JsonSerializer.Serialize(created, JsonOptions),
            Metadata = new Dictionary<string, object>
            {
                ["taskId"] = created.Id,
                ["dueDate"] = created.DueDate.ToString("yyyy-MM-dd"),
                ["isWatch"] = created.IsWatch,
                ["watchSessionId"] = created.WatchSessionId ?? "",
                ["nextRunAt"] = created.NextRunAt?.ToString("O") ?? ""
            }
        };
    }

    private static async Task<string> SeedWatchSessionAsync(CalendarTask task, ToolContext context)
    {
        var childStateId = $"watch/{task.Id}";

        var directory = context.Directory ?? string.Empty;
        var worktree = string.IsNullOrWhiteSpace(context.Worktree) ? directory : context.Worktree;

        var systemMessage =
            "You are an autonomous calendar watch running headlessly on a schedule — there is no human present in this " +
            "conversation. Each turn you are asked to perform a check, compare it against the last observed state, and " +
            "raise an inbox alert (the question tool with broadcast=true) only when the notify criteria is met. " +
            "Read and inspect freely. Before any write, update, exec, or otherwise state-changing action, broadcast an " +
            "alert describing what you found and the action you propose, then stop and leave the action for the human.";

        var childState = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            Agent = "watch",
            Directory = directory,
            Worktree = worktree,
            ProjectId = context.ProjectId,
            FullPermissionMode = true,
            Messages = new List<Message>
            {
                new()
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "system",
                    Content = systemMessage
                }
            }
        };

        var persistence = new ConversationPersistenceService(childStateId, context.ProjectId);
        await persistence.SaveStateAsync(childState);

        AutomatonDebug.Log($"CalendarControlTool.SeedWatchSessionAsync: seeded child session {childStateId} for watch {task.Id}");
        return childStateId;
    }

    private async Task<ToolResult> ListAsync(CalendarControlToolParameters p)
    {
        DateTime? from = !string.IsNullOrWhiteSpace(p.From) ? DateTime.Parse(p.From) : null;
        DateTime? to = !string.IsNullOrWhiteSpace(p.To) ? DateTime.Parse(p.To) : null;

        var tasks = await _calendarService.ListTasksAsync(from, to, p.Status, p.TaskType);

        var output = JsonSerializer.Serialize(new { tasks }, JsonOptions);
        return new ToolResult
        {
            Title = $"Calendar tasks ({tasks.Count})",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["count"] = tasks.Count,
                ["from"] = from?.ToString("yyyy-MM-dd") ?? "any",
                ["to"] = to?.ToString("yyyy-MM-dd") ?? "any"
            }
        };
    }

    private async Task<ToolResult> UpdateAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.TaskId))
            throw new ArgumentException("taskId is required for update");

        var updates = new CalendarTask { Id = p.TaskId };

        if (p.Title != null) updates.Title = p.Title;
        if (p.Description != null) updates.Description = p.Description;
        if (p.DueDate != null) updates.DueDate = DateTime.Parse(p.DueDate);
        if (p.DueTime != null) updates.DueTime = p.DueTime;
        if (p.Recurrence != null) updates.Recurrence = Enum.Parse<RecurrenceType>(p.Recurrence, ignoreCase: true);
        if (p.EndAfter.HasValue) updates.EndAfter = p.EndAfter;
        if (p.EndDate != null) updates.EndDate = DateTime.Parse(p.EndDate);
        if (p.Tags != null) updates.Tags = p.Tags;
        if (p.SourceSessionId != null) updates.SourceSessionId = p.SourceSessionId;
        if (p.Objective != null) updates.Objective = p.Objective;
        if (p.IntervalMinutes.HasValue) updates.IntervalMinutes = p.IntervalMinutes;
        if (p.NotifyCriteria != null) updates.NotifyCriteria = p.NotifyCriteria;
        if (p.StopCondition != null) updates.StopCondition = p.StopCondition;
        if (p.LastObservation != null) updates.LastObservation = p.LastObservation;

        await _calendarService.UpdateTaskAsync(updates);

        var updated = await _calendarService.GetTaskAsync(p.TaskId);
        return new ToolResult
        {
            Title = $"Task updated: {updated?.Title ?? p.TaskId}",
            Output = JsonSerializer.Serialize(updated, JsonOptions),
            Metadata = new Dictionary<string, object> { ["taskId"] = p.TaskId }
        };
    }

    private async Task<ToolResult> DeleteAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.TaskId))
            throw new ArgumentException("taskId is required for delete");

        var task = await _calendarService.GetTaskAsync(p.TaskId);
        await _calendarService.DeleteTaskAsync(p.TaskId);

        return new ToolResult
        {
            Title = $"Task deleted: {task?.Title ?? p.TaskId}",
            Output = $"Deleted task '{task?.Title ?? p.TaskId}' ({p.TaskId})",
            Metadata = new Dictionary<string, object> { ["taskId"] = p.TaskId }
        };
    }

    private async Task<ToolResult> CompleteAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.TaskId))
            throw new ArgumentException("taskId is required for complete");

        DateTime? occurrenceDate = !string.IsNullOrWhiteSpace(p.OccurrenceDate)
            ? DateTime.Parse(p.OccurrenceDate)
            : null;

        var task = await _calendarService.GetTaskAsync(p.TaskId);
        await _calendarService.CompleteTaskAsync(p.TaskId, occurrenceDate);

        var suffix = occurrenceDate.HasValue
            ? $" (occurrence: {occurrenceDate:yyyy-MM-dd})"
            : "";

        return new ToolResult
        {
            Title = $"Task completed: {task?.Title ?? p.TaskId}{suffix}",
            Output = $"Completed task '{task?.Title ?? p.TaskId}'{suffix}",
            Metadata = new Dictionary<string, object>
            {
                ["taskId"] = p.TaskId,
                ["occurrenceDate"] = occurrenceDate?.ToString("yyyy-MM-dd") ?? "all"
            }
        };
    }

    private async Task<ToolResult> CancelAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.TaskId))
            throw new ArgumentException("taskId is required for cancel");

        var task = await _calendarService.GetTaskAsync(p.TaskId);
        await _calendarService.CancelTaskAsync(p.TaskId);

        return new ToolResult
        {
            Title = $"Task cancelled: {task?.Title ?? p.TaskId}",
            Output = $"Cancelled task '{task?.Title ?? p.TaskId}'",
            Metadata = new Dictionary<string, object> { ["taskId"] = p.TaskId }
        };
    }
}
