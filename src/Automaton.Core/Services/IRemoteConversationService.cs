using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;

namespace Automaton.Core.Services;

public interface IRemoteConversationService
{
    Task<RemoteConversationTranscript> SendMessageAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        CancellationToken cancellationToken = default);

    Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        Action<string>? onTextDelta = null,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        Func<PermissionRequest, Task>? askPermission = null,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
        string? calendarTaskId = null,
        RawStreamRecorder? rawStreamRecorder = null,
        IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default);

    void ClearConversation(string stateId);
}
