using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Services;

/// <summary>
/// The saved permission flag and resolved model/configuration for one hosted turn.
/// Optional host observers must copy any values they retain and must not mutate these references.
/// </summary>
public sealed record HostedConversationTurnBinding(string ProviderKey, string ModelId, ProviderConfig Provider,
    string? ReasoningEffort, bool FullPermissionMode, string DisplayName,
    ConversationCompressionSettings Compression, AppConfig Configuration, LlmConfig RuntimeSettings);
