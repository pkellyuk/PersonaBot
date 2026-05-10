using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class SetGoalsToolParameters
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("workingFolder")]
    public string WorkingFolder { get; set; } = string.Empty;

    [JsonPropertyName("downloadedDocs")]
    public List<GoalDownloadedDoc> DownloadedDocs { get; set; } = new();

    [JsonPropertyName("successCriteria")]
    public List<string> SuccessCriteria { get; set; } = new();

    [JsonPropertyName("milestones")]
    public List<GoalMilestone> Milestones { get; set; } = new();

    [JsonPropertyName("plan")]
    public List<string> Plan { get; set; } = new();
}

public class GetGoalsToolParameters
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string? GoalId { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

public class UpdateGoalsToolParameters
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("workingFolder")]
    public string? WorkingFolder { get; set; }

    [JsonPropertyName("downloadedDocs")]
    public List<GoalDownloadedDoc>? DownloadedDocs { get; set; }

    [JsonPropertyName("successCriteria")]
    public List<string>? SuccessCriteria { get; set; }

    [JsonPropertyName("milestones")]
    public List<GoalMilestone>? Milestones { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("plan")]
    public List<string>? Plan { get; set; }
}

public class DeleteGoalsToolParameters
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;
}

public class GoalMilestone
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("criteria")]
    public List<string> Criteria { get; set; } = new();

    [JsonPropertyName("dependsOn")]
    public List<string> DependsOn { get; set; } = new();
}

public class GoalDownloadedDoc
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl { get; set; } = string.Empty;

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("fetchedAt")]
    public DateTime? FetchedAt { get; set; }
}
