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
        "Single tool for full calendar task management. Supports one-off and recurring tasks. " +
        "Operations: create, list, update, delete, complete, cancel. " +
        "For 'create', provide operation, taskType (one_off|recurring), title, dueDate (yyyy-MM-dd), " +
        "and optionally dueTime (HH:mm), description, recurrence (daily|weekly|monthly), " +
        "endAfter (int), endDate (yyyy-MM-dd), tags (string[]). " +
        "For 'list', optionally provide from, to (yyyy-MM-dd), status (pending|completed|cancelled), " +
        "and taskType filter. " +
        "For 'update', provide taskId and any fields to change. " +
        "For 'delete', 'complete', or 'cancel', provide taskId. " +
        "For 'complete' on a recurring task, also provide occurrenceDate (yyyy-MM-dd).";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["operation"] = Property("string", "Calendar operation to perform.",
                new List<string> { "create", "list", "update", "delete", "complete", "cancel" }),

            // ── create / update ──
            ["taskType"] = Property("string", "Task type: 'one_off' for single tasks, 'recurring' for repeating tasks.",
                new List<string> { "one_off", "recurring" }),
            ["title"] = Property("string", "Task title."),
            ["description"] = Property("string", "Optional task description."),
            ["dueDate"] = Property("string", "Due date in ISO 8601 format (yyyy-MM-dd). For recurring tasks, the first occurrence date."),
            ["dueTime"] = Property("string", "Optional time in HH:mm format."),
            ["recurrence"] = Property("string", "Recurrence rule: 'daily', 'weekly', or 'monthly'. Only for recurring tasks.",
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
                new List<string> { "pending", "completed", "cancelled" })
        },
        new List<string> { "operation" });

    protected override async Task<ToolResult> ExecuteInternalAsync(
        CalendarControlToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"CalendarControlTool.ExecuteInternalAsync: operation={parameters.Operation}");

        return parameters.Operation switch
        {
            "create" => await CreateAsync(parameters),
            "list" => await ListAsync(parameters),
            "update" => await UpdateAsync(parameters),
            "delete" => await DeleteAsync(parameters),
            "complete" => await CompleteAsync(parameters),
            "cancel" => await CancelAsync(parameters),
            _ => throw new ArgumentException($"Unknown operation: {parameters.Operation}")
        };
    }

    private async Task<ToolResult> CreateAsync(CalendarControlToolParameters p)
    {
        if (string.IsNullOrWhiteSpace(p.Title))
            throw new ArgumentException("title is required for create");
        if (string.IsNullOrWhiteSpace(p.DueDate))
            throw new ArgumentException("dueDate is required for create");

        var taskType = p.TaskType == "recurring"
            ? CalendarTaskType.Recurring
            : CalendarTaskType.OneOff;

        CalendarTask task = new()
        {
            TaskType = taskType,
            Title = p.Title,
            Description = p.Description,
            DueDate = DateTime.Parse(p.DueDate),
            DueTime = p.DueTime,
            Tags = p.Tags ?? new()
        };

        if (taskType == CalendarTaskType.Recurring)
        {
            if (!string.IsNullOrWhiteSpace(p.Recurrence))
                task.Recurrence = Enum.Parse<RecurrenceType>(p.Recurrence, ignoreCase: true);
            task.EndAfter = p.EndAfter;
            if (!string.IsNullOrWhiteSpace(p.EndDate))
                task.EndDate = DateTime.Parse(p.EndDate);
        }

        var created = await _calendarService.CreateTaskAsync(task);

        return new ToolResult
        {
            Title = $"Task created: {created.Title}",
            Output = JsonSerializer.Serialize(created, JsonOptions),
            Metadata = new Dictionary<string, object>
            {
                ["taskId"] = created.Id,
                ["dueDate"] = created.DueDate.ToString("yyyy-MM-dd")
            }
        };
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
