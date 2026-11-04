using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;

namespace Automaton.Cli.Services;

/// <summary>Incoming/scheduled turns own a budget; nested foreground calls inherit the caller's budget.</summary>
internal sealed class CliBudgetedConversationService(IRemoteConversationInteractions inner, CancellationToken shutdown, CliHostedWork? workHost = null) : IRemoteConversationInteractions
{
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken token, bool scheduled = false)
    {
        if (!scheduled && ExecutionBudgetScope.Current is CliExecutionBudget current)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown, current.Token);
            try { current.Check(); var result = await run(lifetime.Token).ConfigureAwait(false); current.Check(); return result; }
            catch (Exception) when (current.Failure != null) { throw current.Failure; }
        }
        return workHost == null
            ? await RunOwnedAsync(run, token).ConfigureAwait(false)
            : await workHost.RunAsync("CLI conversation", lifetime => RunOwnedAsync(run, lifetime), token).ConfigureAwait(false);
    }

    private async Task<T> RunOwnedAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken token)
    {
        using var application = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
        await using var budget = new CliExecutionBudget(CliExecutionLimits.Interactive, application.Token);
        using var scope = ExecutionBudgetScope.Enter(budget);
        try
        {
            var result = await run(budget.Token).ConfigureAwait(false); budget.Check();
            if (budget.HasOutstandingOperations) throw new InvalidOperationException("Managed operations were still running when the turn returned.");
            return result;
        }
        catch (Exception) when (budget.Failure != null) { throw budget.Failure; }
    }
    public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) =>
        RunAsync(token => inner.SendMessageAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, token), cancellationToken);
    public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
        string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
        RunAsync(token => inner.SendMessageWithStreamingAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, onTextDelta, onStreamEvent, askPermission, askQuestion,
            calendarTaskId, rawStreamRecorder, attachments, token), cancellationToken, scheduled: calendarTaskId != null);
    public Task<RemoteConversationTranscript> SendMessageWithCancellableInteractionsAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        RemoteConversationInteractions interactions, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
        RunAsync(token => inner.SendMessageWithCancellableInteractionsAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, interactions, onTextDelta, onStreamEvent,
            calendarTaskId, rawStreamRecorder, attachments, token), cancellationToken, scheduled: calendarTaskId != null);
    public void ClearConversation(string stateId) => inner.ClearConversation(stateId);
    public Task<ReplySuggestionBody> SuggestNextUserMessageAsync(string stateId, CancellationToken cancellationToken = default) =>
        RunAsync(token => inner.SuggestNextUserMessageAsync(stateId, token), cancellationToken);
}
