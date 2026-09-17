using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

// Parameters of the goal tracking tools (GOALSUPDATE.md §6.1). None of them carries an author,
// a claimant, a run id or a kind of proof: those come from the calling chat, never from the model.

public class GoalStatusToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string? GoalId { get; set; }

    [JsonPropertyName("item")]
    public string? Item { get; set; }

    [JsonPropertyName("offset")]
    public int? Offset { get; set; }
}

public class GoalFocusToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;
}

public class GoalTaskToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("task")]
    public string Task { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("evidence")]
    public string? Evidence { get; set; }

    [JsonPropertyName("ran")]
    public string? Ran { get; set; }

    [JsonPropertyName("saw")]
    public string? Saw { get; set; }

    [JsonPropertyName("artefact")]
    public string? Artefact { get; set; }

    /// <summary>Not in the schema; the usual spelling, accepted when a model reaches for it.</summary>
    [JsonPropertyName("artifact")]
    public string? Artifact { get; set; }

    [JsonPropertyName("blockedReason")]
    public string? BlockedReason { get; set; }
}

public class GoalTaskEditToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("op")]
    public string Op { get; set; } = string.Empty;

    [JsonPropertyName("task")]
    public string? Task { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("after")]
    public string? After { get; set; }

    [JsonPropertyName("dependsOn")]
    public List<string>? DependsOn { get; set; }
}

public class GoalCriterionToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("criterion")]
    public string Criterion { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("evidence")]
    public string? Evidence { get; set; }

    [JsonPropertyName("ran")]
    public string? Ran { get; set; }

    [JsonPropertyName("saw")]
    public string? Saw { get; set; }

    [JsonPropertyName("artefact")]
    public string? Artefact { get; set; }

    /// <summary>Not in the schema; the usual spelling, accepted when a model reaches for it.</summary>
    [JsonPropertyName("artifact")]
    public string? Artifact { get; set; }
}

public class GoalCriterionEditToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("op")]
    public string Op { get; set; } = string.Empty;

    [JsonPropertyName("criterion")]
    public string? Criterion { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Null leaves the command alone; an empty string removes it.</summary>
    [JsonPropertyName("checkCommand")]
    public string? CheckCommand { get; set; }

    [JsonPropertyName("requiredProof")]
    public string? RequiredProof { get; set; }
}

public class GoalCheckToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("criterion")]
    public string? Criterion { get; set; }
}

public class GoalNoteToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "note";

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("task")]
    public string? Task { get; set; }
}

public class GoalJournalToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("max")]
    public int? Max { get; set; }

    [JsonPropertyName("before")]
    public long? Before { get; set; }
}

public class ReportOutcomeToolParameters
{
    [JsonPropertyName("result")]
    public string Result { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("question")]
    public string? Question { get; set; }
}

public class GoalCompleteToolParameters
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;
}
