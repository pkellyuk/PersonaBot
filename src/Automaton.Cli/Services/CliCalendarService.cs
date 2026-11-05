using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed class CliCalendarService(CalendarService? calendar = null)
{
    internal CalendarService Calendar { get; } = calendar ?? new();
    internal static readonly JsonSerializerOptions DraftJson = new() { PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static CalendarTaskDraft Draft(string json)
    {
        if (json.Length > 65536) throw new ArgumentException("Calendar definitions must be at most 64 KiB.");
        try
        {
            var draft = JsonSerializer.Deserialize<CalendarTaskDraft>(json, DraftJson) ?? throw new ArgumentException("Supply a calendar definition object.");
            if (draft.Recurrence != null && !Enum.GetNames<RecurrenceType>().Contains(draft.Recurrence, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Use a named recurrence: Minutely, Hourly, Daily, Weekly or Monthly.");
            return draft;
        }
        catch (JsonException ex) { throw new ArgumentException("Invalid calendar definition: " + ex.Message, ex); }
    }

    internal async Task<CalendarTask> Get(string id) => await Calendar.GetTaskAsync(id)
        ?? throw new ArgumentException("Calendar entry not found. Use calendar list --all.");

    internal async Task<CalendarTask> Create(CalendarTaskDraft draft, string chat, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var task = PrepareNew(draft, chat);
        return await Calendar.CreateTaskAsync(task);
    }

    internal CalendarTask PrepareNew(CalendarTaskDraft draft, string chat)
    {
        if (draft.Kind == null || draft.Title == null || draft.Instructions == null)
            throw new ArgumentException("New calendar definitions require title, instructions and kind.");
        if (!string.Equals(draft.Kind.Trim(), CalendarTaskDraft.KindCheck, StringComparison.OrdinalIgnoreCase) && (draft.DueDate == null || draft.DueTime == null || draft.TimeZoneId == null))
            throw new ArgumentException("A scheduled task requires an explicit dueDate, dueTime and timeZoneId.");
        var target = new CliWorkspaceService().ResolveChat(chat);
        if (draft.ConversationId != null && new CliWorkspaceService().ResolveChat(draft.ConversationId).StateId != target.StateId)
            throw new ArgumentException("The definition's conversationId differs from --chat.");
        var task = new CalendarTask(); draft.ApplyTo(task);
        task.SourceSessionId = target.StateId; task.Schedule.TargetSessionId = target.StateId;
        CalendarSchedule.Validate(task);
        task.NextRunAt = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
        return task;
    }

    internal async Task<CalendarTask> Edit(string id, CalendarTaskDraft draft, CancellationToken token, string? expectedStamp = null)
    {
        token.ThrowIfCancellationRequested();
        var stamp = expectedStamp ?? Stamp(id);
        var task = await Get(id);
        if (task.IsClaimed) throw new InvalidOperationException("Stop the owned run and wait before editing this entry.");
        // Get returns a detached definition. Unsupplied draft fields are preserved.
        draft.ApplyTo(task);
        if (draft.ConversationId != null)
        {
            var chat = new CliWorkspaceService().ResolveChat(draft.ConversationId);
            task.Schedule.TargetSessionId = chat.StateId;
        }
        var reschedule = draft.Kind != null || draft.DueDate != null || draft.DueTime != null || draft.TimeZoneId != null ||
            draft.Recurrence != null || draft.Interval != null || draft.WeekdaysOnly != null || draft.EndMode != null || draft.EndCount != null || draft.EndDate != null;
        CalendarSchedule.Validate(task); token.ThrowIfCancellationRequested();
        await Calendar.SaveDefinitionAsync(task, reschedule, stamp);
        return await Get(id);
    }

    internal string Stamp(string id) => ConfigDatabase.Instance.Query("SELECT UpdatedAt FROM CalendarTasks WHERE Id=@id", new SqliteParameter("@id", id))
        .FirstOrDefault()?["UpdatedAt"] as string ?? throw new ArgumentException("Calendar entry not found.");

    internal async Task<object> Show(string id)
    {
        var editStamp = Stamp(id);
        var task = await Get(id);
        object? schedule = null; string? validationError = null;
        try { schedule = CalendarTaskDraft.Preview(task, DateTime.UtcNow); }
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException) { validationError = ex.Message; }
        return new { task, editStamp, schedule, validationError, runs = (await Calendar.ListRunsAsync(id)).Take(100),
            occurrences = await Calendar.GetOccurrencesAsync(id), host = "Execution requires the interactive CLI to stay running. Management commands do not start a scheduler." };
    }

    internal static DateTime Occurrence(CalendarTask task, string value)
    {
        var date = CliScheduleCommand.Date(value);
        if (task.IsWatch || !task.Recurrence.HasValue || !CalendarService.IsDateBasedRecurrence(task.Recurrence.Value) ||
            !CalendarService.ComputeOccurrences(task, date, date).Contains(date))
            throw new ArgumentException("This date is not a date-based occurrence of the selected schedule. Use series completion for sub-day schedules.");
        return date;
    }

    internal async Task<string> LocalSource(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("This record has no source conversation.");
        var state = Calendar.ResolveStateId(reference) ?? Calendar.ResolveThreadStateId(reference);
        if (state == null) throw new ArgumentException("The source conversation is not saved in this CLI profile.");
        // Ensure workspace activation can resolve standalone/child conversations too.
        var chat = new CliWorkspaceService().ResolveChat(state);
        await Task.CompletedTask;
        return chat.StateId;
    }
}
