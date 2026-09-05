using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class CalendarControlToolParameters
{
    [JsonPropertyName("operation")]
    public string Operation { get; set; } = string.Empty;

    // ── create / update ──
    [JsonPropertyName("taskType")]
    public string? TaskType { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("dueDate")]
    public string? DueDate { get; set; }

    [JsonPropertyName("dueTime")]
    public string? DueTime { get; set; }

    [JsonPropertyName("recurrence")]
    public string? Recurrence { get; set; }

    [JsonPropertyName("endAfter")]
    public int? EndAfter { get; set; }

    [JsonPropertyName("endDate")]
    public string? EndDate { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    // ── update / delete / complete / cancel ──
    [JsonPropertyName("taskId")]
    public string? TaskId { get; set; }

    // ── complete (recurring occurrence) ──
    [JsonPropertyName("occurrenceDate")]
    public string? OccurrenceDate { get; set; }

    // ── list filters ──
    [JsonPropertyName("from")]
    public string? From { get; set; }

    [JsonPropertyName("to")]
    public string? To { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    // ── watch fields (AI-managed scheduled checks) ──
    [JsonPropertyName("isWatch")]
    public bool? IsWatch { get; set; }

    [JsonPropertyName("sourceSessionId")]
    public string? SourceSessionId { get; set; }

    [JsonPropertyName("objective")]
    public string? Objective { get; set; }

    [JsonPropertyName("intervalMinutes")]
    public int? IntervalMinutes { get; set; }

    [JsonPropertyName("notifyCriteria")]
    public string? NotifyCriteria { get; set; }

    [JsonPropertyName("stopCondition")]
    public string? StopCondition { get; set; }

    [JsonPropertyName("lastObservation")]
    public string? LastObservation { get; set; }
    [JsonPropertyName("targetSessionId")]
    public string? TargetSessionId { get; set; }
    [JsonPropertyName("timeZoneId")]
    public string? TimeZoneId { get; set; }
    [JsonPropertyName("recurrenceInterval")]
    public int? RecurrenceInterval { get; set; }
    [JsonPropertyName("weekdaysOnly")]
    public bool? WeekdaysOnly { get; set; }
    [JsonPropertyName("notificationPolicy")]
    public string? NotificationPolicy { get; set; }
    [JsonPropertyName("missedRunPolicy")]
    public string? MissedRunPolicy { get; set; }
    [JsonPropertyName("nextRunAt")]
    public string? NextRunAt { get; set; }
    [JsonPropertyName("clearEnd")]
    public bool? ClearEnd { get; set; }
}
