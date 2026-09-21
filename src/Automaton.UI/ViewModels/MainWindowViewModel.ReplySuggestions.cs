using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // SUGGESTED NEXT REPLY (SUGGESTREPLY.md)
    // ============================================================================
    //
    // After a turn the host that ran it predicts the user's next message. It is shown as the
    // chat box placeholder, and Tab puts it into the box. Nothing here ever sends it.

    /// <summary>The suggestion for the chat on screen, or null.</summary>
    public string? CurrentReplySuggestion => _currentChatSession?.ReplySuggestion;

    public bool HasReplySuggestion => !string.IsNullOrEmpty(CurrentReplySuggestion);

    /// <summary>
    /// Asks the host that ran this session's turn for a suggested next reply, if the chat is in
    /// a state where one could be shown. Called once a turn has finished successfully.
    /// </summary>
    private async Task RequestReplySuggestionAsync(ChatSessionState session)
    {
        if (session == null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: Entry - session={session.Key}");
        var notNow = WhyNoReplySuggestionNow(session);
        if (notNow != null)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: Exit - not requested for session={session.Key}: {notNow}");
            return;
        }

        if (_serviceProvider == null)
        {
            AutomatonDebug.LogWarning($"[ReplySuggestion] RequestReplySuggestionAsync: Exit - no service provider, session={session.Key}");
            return;
        }

        CancelReplySuggestion(session, "a newer request replaces it");
        var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        session.ReplySuggestionCancellation = cancellation;
        var messageCountAtRequest = session.Messages.Count;
        var target = GetConversationRoute(session);
        var input = new SessionInputBody
        {
            Kind = SessionInputBody.KindConversationSuggestReply,
            StateId = GetConversationStateId(session),
            DisplayName = GetConversationDisplayName(session),
            FallbackWorkingDirectory = GetConversationFallbackWorkingDirectory(session)
        };

        AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: asking {target.DeviceName} - session={session.Key}, stateId={input.StateId}, messages={messageCountAtRequest}");
        ReplySuggestionBody? answer = null;
        try
        {
            var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
            var result = await remoteSessionService.QueryAsync(
                target.DeviceId,
                target.DeviceName,
                input,
                recordInSession: false,
                cancellationToken: cancellation.Token);

            if (!result.Success)
            {
                AutomatonDebug.LogWarning($"[ReplySuggestion] RequestReplySuggestionAsync: host refused - session={session.Key}: {result.Output}");
                return;
            }

            answer = JsonSerializer.Deserialize<ReplySuggestionBody>(result.Output);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: Exit - cancelled, session={session.Key}");
            return;
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogError($"[ReplySuggestion] RequestReplySuggestionAsync: unreadable answer - session={session.Key}: {ex.Message}");
            return;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ReplySuggestion] RequestReplySuggestionAsync: failed - session={session.Key}, {ex.GetType().Name}: {ex.Message}");
            return;
        }
        finally
        {
            if (ReferenceEquals(session.ReplySuggestionCancellation, cancellation))
            {
                session.ReplySuggestionCancellation = null;
            }

            cancellation.Dispose();
        }

        if (answer?.Suggestion == null)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: Exit - no suggestion for session={session.Key}: {answer?.SkippedReason ?? "empty answer"}");
            return;
        }

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => ShowReplySuggestion(session, answer.Suggestion, messageCountAtRequest));
        AutomatonDebug.Log($"[ReplySuggestion] RequestReplySuggestionAsync: Exit - session={session.Key}");
    }

    /// <summary>
    /// Why a suggestion should not be asked for, or shown, right now; null when it may.
    /// </summary>
    private string? WhyNoReplySuggestionNow(ChatSessionState session)
    {
        if (!ReferenceEquals(session, _currentChatSession))
        {
            return "chat is not the one on screen";
        }

        if (session.IsReadOnly)
        {
            return "chat is read-only";
        }

        if (session.IsProcessing)
        {
            return "chat is processing";
        }

        if (session.QueuedInputs.Count > 0)
        {
            return $"{session.QueuedInputs.Count} queued message(s) will be sent next";
        }

        if (!string.IsNullOrEmpty(InputText))
        {
            return "the chat box is not empty";
        }

        if (IsChatDirectorComposerMode)
        {
            return "the Director composer is active";
        }

        if (ActiveThreadAutomationEnabled || ActiveThreadDreamEnabled)
        {
            return "Auto or Dream is driving this chat";
        }

        return null;
    }

    private void ShowReplySuggestion(ChatSessionState session, string suggestion, int messageCountAtRequest)
    {
        var stale = WhyNoReplySuggestionNow(session);
        if (stale == null && session.Messages.Count != messageCountAtRequest)
        {
            stale = $"the chat moved on ({messageCountAtRequest} -> {session.Messages.Count} messages)";
        }

        if (stale != null)
        {
            AutomatonDebug.Log($"[ReplySuggestion] ShowReplySuggestion: discarded as stale - session={session.Key}: {stale}");
            return;
        }

        session.ReplySuggestion = suggestion;
        NotifyReplySuggestionChanged();
        AutomatonDebug.Log($"[ReplySuggestion] ShowReplySuggestion: shown - session={session.Key}, length={suggestion.Length}");
    }

    /// <summary>
    /// Clears the session's suggestion and cancels any request still in flight for it.
    /// Cancelling reaches the host as session_cancel, which aborts the model request.
    /// </summary>
    private void CancelReplySuggestion(ChatSessionState? session, string reason)
    {
        if (session == null)
        {
            return;
        }

        var cancellation = session.ReplySuggestionCancellation;
        var hadSuggestion = session.ReplySuggestion != null;
        if (cancellation == null && !hadSuggestion)
        {
            return;
        }

        session.ReplySuggestionCancellation = null;
        session.ReplySuggestion = null;
        if (cancellation != null)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The request finished between the read above and here; nothing is left to stop.
            }
        }

        AutomatonDebug.Log($"[ReplySuggestion] CancelReplySuggestion: session={session.Key}, cleared={hadSuggestion}, cancelledRequest={cancellation != null}, reason={reason}");
        if (ReferenceEquals(session, _currentChatSession))
        {
            NotifyReplySuggestionChanged();
        }
    }

    /// <summary>
    /// Puts the suggestion into the empty chat box, for Tab. Returns false, and leaves the key
    /// to do whatever it normally does, when there is nothing to accept.
    /// </summary>
    public bool TryAcceptReplySuggestion()
    {
        var session = _currentChatSession;
        var suggestion = session?.ReplySuggestion;
        if (session == null || string.IsNullOrEmpty(suggestion))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(InputText))
        {
            AutomatonDebug.Log($"[ReplySuggestion] TryAcceptReplySuggestion: not accepted, the chat box already has text - session={session.Key}");
            return false;
        }

        session.ReplySuggestion = null;
        InputText = suggestion;
        NotifyReplySuggestionChanged();
        AutomatonDebug.Log($"[ReplySuggestion] TryAcceptReplySuggestion: accepted by Tab - session={session.Key}, length={suggestion.Length}");
        return true;
    }

    /// <summary>Typing in the box dismisses the suggestion for good, as does any text arriving there.</summary>
    private void OnInputTextChangedForReplySuggestion(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var session = _currentChatSession;
        if (session == null || (session.ReplySuggestion == null && session.ReplySuggestionCancellation == null))
        {
            return;
        }

        CancelReplySuggestion(session, "the user started typing");
    }

    private void NotifyReplySuggestionChanged()
    {
        OnPropertyChanged(nameof(CurrentReplySuggestion));
        OnPropertyChanged(nameof(HasReplySuggestion));
        OnPropertyChanged(nameof(ChatComposerWatermark));
    }
}
