using System.Text.Json.Serialization;
using Automaton.Core.Interfaces;

namespace Automaton.Core.Models;

public sealed class RemoteConversationStreamEvent
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("toolName")]
    public string? ToolName { get; set; }

    [JsonPropertyName("toolArguments")]
    public Dictionary<string, object>? ToolArguments { get; set; }

    [JsonPropertyName("toolResult")]
    public ToolResult? ToolResult { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("estimatedTokens")]
    public int? EstimatedTokens { get; set; }

    [JsonPropertyName("triggerTokens")]
    public int? TriggerTokens { get; set; }
}
