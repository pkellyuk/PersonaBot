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

    [JsonPropertyName("roleName")]
    public string? RoleName { get; set; }

    [JsonPropertyName("roleText")]
    public string? RoleText { get; set; }

    [JsonPropertyName("estimatedTokens")]
    public int? EstimatedTokens { get; set; }

    [JsonPropertyName("triggerTokens")]
    public int? TriggerTokens { get; set; }

    /// Post-compaction token count. Set on `compaction_completed` events so
    /// remote viewers can show the dialog's "Tokens after" row. Null on legacy
    /// senders and on non-completion events.
    [JsonPropertyName("finalTokens")]
    public int? FinalTokens { get; set; }

    /// Configured context-window ceiling (ConversationCompressionSettings.ContextLimitTokens).
    /// Lets remote viewers show the dialog's "Max tokens" row. Null on legacy
    /// senders.
    [JsonPropertyName("limitTokens")]
    public int? LimitTokens { get; set; }
}
