using Automaton.Core.Interfaces;

using Automaton.Core.Services;

namespace Automaton.Core.Models;

public sealed class RemoteConversationTranscript
{
    public string DisplayName { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string StateId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string Worktree { get; set; } = string.Empty;
    public string LastSavedAt { get; set; } = string.Empty;
    public bool UseRolesEnabled { get; set; }
    public bool ShowThinkingEnabled { get; set; } = true;
    public bool ShowToolCallsEnabled { get; set; } = true;
    public bool CollapseThinkingEnabled { get; set; }
    public bool CollapseToolCallsEnabled { get; set; }
    public string? SelectedProviderKey { get; set; }
    public string? SelectedModelId { get; set; }
    public string? ReasoningEffort { get; set; }
    public bool IsProcessing { get; set; }
    public string? StatusText { get; set; }
    public string? ContextUsage { get; set; }
    public List<RemoteConversationModelOption> AvailableModels { get; set; } = [];
    public List<RemoteConversationTranscriptMessage> Messages { get; set; } = [];

    /// <summary>
    /// True when the server had more messages than <c>MaxMessages</c> and truncated the response.
    /// The client can re-request without the limit to get the full transcript.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }

    /// <summary>
    /// Total number of messages stored on the server for this conversation.
    /// When <c>HasMore</c> is true, this is larger than <c>Messages.Count</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("totalMessageCount")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalMessageCount { get; set; }

    public static string BuildContextUsage(IEnumerable<Message> messages, ConversationCompressionSettings? settings)
    {
        var tokenCount = ConversationContextCompressor.EstimateTokens(messages);
        var maxContextTokens = settings?.ContextLimitTokens;
        return maxContextTokens.HasValue && maxContextTokens > 0
            ? $"Context: {tokenCount} tokens{Environment.NewLine}Max: {maxContextTokens}  {(int)Math.Round((double)tokenCount / maxContextTokens.Value * 100)}%"
            : $"Context: {tokenCount} tokens";
    }
}

public sealed class RemoteConversationModelOption
{
    public string? ProviderKey { get; set; }
    public string? ModelId { get; set; }
    public string Label { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

public sealed class RemoteConversationTranscriptMessage
{
    public string Id { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<MessagePart> Parts { get; set; } = [];
}
