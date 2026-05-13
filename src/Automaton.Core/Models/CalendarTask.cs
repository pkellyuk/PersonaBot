using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

/// <summary>
/// Status of a calendar task or occurrence.
/// </summary>
public enum CalendarTaskStatus
{
    Pending,
    Completed,
    Cancelled
}

/// <summary>
/// Task type for calendar entries.
/// </summary>
public enum CalendarTaskType
{
    OneOff,
    Recurring
}

/// <summary>
/// Recurrence rule for recurring calendar tasks.
/// </summary>
public enum RecurrenceType
{
    Daily,
    Weekly,
    Monthly
}

/// <summary>
/// Represents a calendar task stored in config.db.
/// </summary>
public class CalendarTask
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("taskType")]
    public CalendarTaskType TaskType { get; set; } = CalendarTaskType.OneOff;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("dueDate")]
    public DateTime DueDate { get; set; } = DateTime.Today;

    [JsonPropertyName("dueTime")]
    public string? DueTime { get; set; }

    [JsonPropertyName("recurrence")]
    public RecurrenceType? Recurrence { get; set; }

    [JsonPropertyName("endAfter")]
    public int? EndAfter { get; set; }

    [JsonPropertyName("endDate")]
    public DateTime? EndDate { get; set; }

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    [JsonPropertyName("status")]
    public CalendarTaskStatus Status { get; set; } = CalendarTaskStatus.Pending;

    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Tracks completion/cancellation of individual recurring task occurrences.
/// </summary>
public class CalendarTaskOccurrence
{
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("occurrenceDate")]
    public DateTime OccurrenceDate { get; set; }

    [JsonPropertyName("status")]
    public CalendarTaskStatus Status { get; set; } = CalendarTaskStatus.Completed;

    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }
}
