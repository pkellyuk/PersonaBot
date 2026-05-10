using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

/// <summary>
/// Status of a task assigned to a worker.
/// </summary>
public enum TaskStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Represents a task that can be delegated to a worker.
/// </summary>
public class TaskModel
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public TaskStatus Status { get; set; } = TaskStatus.Pending;

    [JsonPropertyName("workerType")]
    public string WorkerType { get; set; } = "build"; // build, plan, explore, general

    [JsonPropertyName("assignedWorker")]
    public string? AssignedWorker { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("startedAt")]
    public DateTime? StartedAt { get; set; }

    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }

    [JsonPropertyName("result")]
    public string? Result { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, object> Metadata { get; set; } = new();

    [JsonPropertyName("parentTaskId")]
    public string? ParentTaskId { get; set; }

    [JsonPropertyName("subtasks")]
    public List<TaskModel> Subtasks { get; set; } = new();
}

/// <summary>
/// Result of task execution.
/// </summary>
public class TaskResult
{
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("output")]
    public string Output { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, object> Metadata { get; set; } = new();
}