using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;

namespace Automaton.Core.Services;

/// <summary>Optional owner capability; existing conversation runners retain their original contract.</summary>
public interface IRemoteConversationInteractions : IRemoteConversationService
{
    Task<RemoteConversationTranscript> SendMessageWithCancellableInteractionsAsync(
        string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        RemoteConversationInteractions interactions,
        Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null,
        IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default);
}

public sealed record RemoteConversationInteractions(
    Func<PermissionRequest, CancellationToken, Task> Permission,
    Func<QuestionRequest, CancellationToken, Task<QuestionResponse>> Question);
