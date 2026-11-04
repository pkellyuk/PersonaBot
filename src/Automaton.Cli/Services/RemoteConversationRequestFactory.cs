using Automaton.Core.Models;

namespace Automaton.Cli.Services;

/// <summary>
/// Builds the existing Core protocol payload used to execute a conversation turn on
/// a selected peer. Kept CLI-local so request construction can be tested without a
/// live transport or changes to shared projects.
/// </summary>
internal static class RemoteConversationRequestFactory
{
    public static SessionInputBody CreateStreamingSend(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        string? systemPrompt = null,
        List<ChatAttachment>? attachments = null,
        int? promptProtocolVersion = null)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("Remote conversation state id is required.", nameof(stateId));
        }

        if (string.IsNullOrWhiteSpace(userMessage) && attachments?.Count is not > 0)
        {
            throw new ArgumentException("Remote conversation message is required.", nameof(userMessage));
        }

        return new SessionInputBody
        {
            Kind = SessionInputBody.KindConversationSendStreaming,
            StateId = stateId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? stateId : displayName,
            FallbackWorkingDirectory = fallbackWorkingDirectory,
            UserMessage = userMessage,
            SystemPrompt = systemPrompt,
            Attachments = attachments,
            AttachmentProtocolVersion = attachments?.Count > 0 ? 1 : null,
            PromptProtocolVersion = promptProtocolVersion == 1 ? 1 : null,
        };
    }
}
