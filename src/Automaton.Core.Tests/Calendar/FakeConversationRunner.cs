using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// Stand-in for the headless turn runner. Records every call and lets a test decide what the
/// "LLM" does: answer, throw, ask for permission, or run something against the database mid-turn.
/// </summary>
public sealed class FakeConversationRunner : IRemoteConversationService
{
    public sealed record Call(string StateId, string DisplayName, string Prompt, string? CalendarTaskId);

    private readonly object _sync = new();
    private readonly List<Call> _calls = new();

    /// <summary>Called on every turn; return the assistant's reply. Receives the permission callback so a test can trigger it.</summary>
    public Func<Call, Func<PermissionRequest, Task>?, CancellationToken, Task<string>> OnTurn { get; set; } =
        (_, _, _) => Task.FromResult("Done.");

    public IReadOnlyList<Call> Calls
    {
        get
        {
            lock (_sync)
            {
                return _calls.ToArray();
            }
        }
    }

    public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default)
    {
        return SendMessageWithStreamingAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, cancellationToken: cancellationToken);
    }

    public async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(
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
        CancellationToken cancellationToken = default)
    {
        var call = new Call(stateId, displayName, userMessage, calendarTaskId);
        lock (_sync)
        {
            _calls.Add(call);
        }

        var reply = await OnTurn(call, askPermission, cancellationToken).ConfigureAwait(false);
        onTextDelta?.Invoke(reply);
        return new RemoteConversationTranscript
        {
            StateId = stateId,
            DisplayName = displayName,
            Messages =
            [
                new RemoteConversationTranscriptMessage { Id = "user-1", Role = "user", Content = userMessage },
                new RemoteConversationTranscriptMessage { Id = "assistant-1", Role = "assistant", Content = reply }
            ]
        };
    }

    public void ClearConversation(string stateId)
    {
    }
}
