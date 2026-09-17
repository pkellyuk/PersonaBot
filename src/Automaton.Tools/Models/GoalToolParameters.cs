using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Tools.Models;

/// <summary>
/// One success criterion as set_goals and update_goals take it (GOALSUPDATE.md §24.2): an
/// object with its proof, or a plain string, which is how every model wrote them before.
/// </summary>
[JsonConverter(typeof(GoalCriterionInputConverter))]
public class GoalCriterionInput
{
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("checkCommand")]
    public string? CheckCommand { get; set; }

    [JsonPropertyName("requiredProof")]
    public string? RequiredProof { get; set; }
}

public sealed class GoalCriterionInputConverter : JsonConverter<GoalCriterionInput>
{
    public override GoalCriterionInput? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return new GoalCriterionInput { Description = reader.GetString() ?? string.Empty };
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            AutomatonDebug.LogWarning($"GoalCriterionInputConverter.Read: refused a {reader.TokenType} where a criterion was expected");
            throw new JsonException("Each success criterion must be a string or an object with a description.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        var input = new GoalCriterionInput();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var text = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            if (string.Equals(property.Name, "description", StringComparison.OrdinalIgnoreCase))
            {
                input.Description = text ?? string.Empty;
            }
            else if (string.Equals(property.Name, "checkCommand", StringComparison.OrdinalIgnoreCase))
            {
                input.CheckCommand = text;
            }
            else if (string.Equals(property.Name, "requiredProof", StringComparison.OrdinalIgnoreCase))
            {
                input.RequiredProof = text;
            }
        }

        return input;
    }

    public override void Write(Utf8JsonWriter writer, GoalCriterionInput value, JsonSerializerOptions options)
    {
        if (writer == null)
        {
            throw new ArgumentNullException(nameof(writer));
        }

        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("description", value.Description);
        if (value.CheckCommand != null)
        {
            writer.WriteString("checkCommand", value.CheckCommand);
        }

        if (value.RequiredProof != null)
        {
            writer.WriteString("requiredProof", value.RequiredProof);
        }

        writer.WriteEndObject();
    }
}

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
    public List<GoalCriterionInput> SuccessCriteria { get; set; } = new();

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
    public List<GoalCriterionInput>? SuccessCriteria { get; set; }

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

    [JsonPropertyName("steps")]
    public List<string> Steps { get; set; } = new();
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
