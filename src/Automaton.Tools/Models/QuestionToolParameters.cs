using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class QuestionToolParameters
{
    [JsonPropertyName("question")]
    public string Question { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public List<QuestionOption>? Options { get; set; }

    [JsonPropertyName("multiSelect")]
    public bool MultiSelect { get; set; } = false;
}

public class QuestionOption
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("markdown")]
    public string? Markdown { get; set; }
}