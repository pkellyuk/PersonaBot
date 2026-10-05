using System;
using System.Linq;
using Avalonia.Media;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Converters;
using Automaton.UI.Models;

namespace Automaton.UI.ViewModels;

/// <summary>
/// How a compaction shows in the app.
///
/// It used to be a dialog over the whole window. A dialog belongs to the window, and a
/// compaction belongs to one chat among several running at once: it covered chats that were
/// not compacting, could be closed while the compaction carried on, and said nothing at all
/// when the summary had failed. Now the chat itself carries it - its busy indicator turns
/// amber and says so, it takes no new input until it is over, and it ends with a line in the
/// chat saying what happened, in red when the summary did not get written.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>The chat a compaction started from this window, not by its host, is running in.</summary>
    private ChatSessionState? _locallyCompactingSession;

    /// <summary>What the busy indicator says.</summary>
    public string BusyLabel => IsCompacting ? "Compacting context" : "LLM busy";

    /// <summary>The busy indicator's colour: amber while compacting.</summary>
    public IBrush BusyBrush => BusyBrushConverter.For(IsCompacting);

    partial void OnIsCompactingChanged(bool value)
    {
        OnPropertyChanged(nameof(BusyLabel));
        OnPropertyChanged(nameof(BusyBrush));
        OnPropertyChanged(nameof(CanSend));
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    private void SetSessionCompacting(ChatSessionState? session, bool isCompacting)
    {
        if (session == null || session.IsCompacting == isCompacting)
        {
            return;
        }

        AutomatonDebug.Log($"[Compaction] SetSessionCompacting: sessionKey={session.Key}, isCompacting={isCompacting}");
        session.IsCompacting = isCompacting;

        var menuItem = FindMenuItemForSession(session.Key);
        if (menuItem != null)
        {
            menuItem.IsCompacting = isCompacting;
        }

        if (ReferenceEquals(session, _currentChatSession))
        {
            IsCompacting = isCompacting;
        }
    }

    /// <summary>Ends a chat's compaction and says in the chat how it went.</summary>
    private void ReportCompaction(ChatSessionState? session, RemoteConversationStreamEvent streamEvent)
    {
        if (session == null || streamEvent == null)
        {
            return;
        }

        SetSessionCompacting(session, false);
        ScheduleSummaryNodeRefresh();

        var (text, isFailure) = DescribeCompaction(streamEvent);
        AutomatonDebug.Log($"[Compaction] ReportCompaction: sessionKey={session.Key}, outcome={streamEvent.CompactionOutcome ?? "(legacy)"}, failure={isFailure}");
        session.Messages.Add(isFailure ? ChatMessage.ErrorMessage(text) : ChatMessage.SystemMessage(text));
        ScrollIfActive(session);
    }

    public static (string Text, bool IsFailure) DescribeCompaction(RemoteConversationStreamEvent streamEvent)
    {
        var before = streamEvent.EstimatedTokens ?? 0;
        var after = streamEvent.FinalTokens ?? 0;
        var sizes = before > 0 && after > 0 ? $"{before:N0} -> {after:N0} tokens" : "sizes not reported";
        var reason = string.IsNullOrWhiteSpace(streamEvent.ErrorMessage) ? "no reason was given" : streamEvent.ErrorMessage.Trim();

        return streamEvent.CompactionOutcome switch
        {
            CompactionOutcomes.Summarised =>
                ($"Context compacted: {sizes}. The older messages were summarised as a new chapter under Summaries.", false),
            CompactionOutcomes.Stub =>
                ($"Context compacted ({sizes}) but THE SUMMARY FAILED: {reason}. The older messages left the model's context with only a stub in their place, so it no longer knows what they said. They are still in the full transcript.", true),
            CompactionOutcomes.NotApplied =>
                ("Compaction ran but changed nothing: there was nothing old enough to summarise.", false),
            CompactionOutcomes.Failed =>
                ($"Compaction failed: {reason}. The context was not reduced.", true),
            _ => ($"Context compacted: {sizes}.", false)
        };
    }

    /// <summary>The open chat a conversation state belongs to, or null when it is not open here.</summary>
    private ChatSessionState? FindSessionForStateId(string? stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        var current = _currentChatSession;
        if (current != null && IsSavedConversationStateForSession(current, stateId))
        {
            return current;
        }

        return _chatSessions.Values.ToList().FirstOrDefault(session => IsSavedConversationStateForSession(session, stateId));
    }
}
