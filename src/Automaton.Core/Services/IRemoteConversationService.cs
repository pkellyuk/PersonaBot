using Automaton.Core.Interfaces;
using Automaton.Core.Models;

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
        string? calendarTaskId = null,
        CancellationToken cancellationToken = default);

    void ClearConversation(string stateId);
}
