using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // CONVERSATION STATE PERSISTENCE
    // ============================================================================


    private void OnConversationStateSaved(Core.Models.ConversationState state)
    {
        // Could add a subtle notification here if desired
        // For now, we keep it silent to avoid distracting the user
    }

    private void OnConversationStateSavedDetailed(ConversationSavedEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId) || info.State == null)
        {
            return;
        }

        PostLiveContextUsage(info);

        Core.Models.ConversationState snapshot;
        try
        {
            snapshot = SnapshotConversationState(info.State);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to snapshot saved conversation state: {ex.Message}");
            return;
        }

        var stateId = info.StateId;
        Dispatcher.UIThread.Post(() => ApplySavedConversationStateToCurrentLocalSession(stateId, snapshot));
    }

    /// <summary>
    /// Moves the context ring on every save of the chat on screen, mid-turn included.
    /// </summary>
    /// <remarks>
    /// A chat whose turns run in this process is saved after every tool round trip, but the
    /// only other feeds of its figure are the transcript at the end of the turn and the
    /// conversation_updated broadcast - which comes from this device and is dropped as a local
    /// echo. Once a transcript has marked the figure host-reported the local estimate stands
    /// aside too, so the ring sat still for a whole turn and then jumped. The figure is worked
    /// out here, on the saving thread, from the same state and settings the broadcast uses, so
    /// it matches what other devices see.
    /// </remarks>
    private void PostLiveContextUsage(ConversationSavedEventInfo info)
    {
        string usage;
        try
        {
            usage = Core.Models.RemoteConversationTranscript.BuildContextUsage(info.State.Messages ?? [], info.State.CompressionSettings);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[ContextUsage] live figure for {info.StateId} not worked out: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        ApplyLiveContextUsage(info.StateId, usage, "save");
    }

    /// <summary>The figure raised before each model request of a turn running in this process.</summary>
    private void OnConversationContextUsage(ConversationContextUsageEventInfo info)
    {
        if (info == null)
        {
            return;
        }

        ApplyLiveContextUsage(info.StateId, info.ContextUsage, "turn");
    }

    /// <summary>Shows a live context figure if it belongs to the local chat on screen.</summary>
    private void ApplyLiveContextUsage(string stateId, string usage, string source)
    {
        if (string.IsNullOrWhiteSpace(stateId) || string.IsNullOrWhiteSpace(usage))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var session = _currentChatSession;
            if (session == null ||
                session.IsRemoteConversation ||
                !IsSavedConversationStateForSession(session, stateId))
            {
                return;
            }

            session.ContextUsage = usage;
            session.ContextUsageFromHost = true;
            LogContextUsageChange(
                session,
                usage,
                $"[ContextUsage] {session.Key}: live from {source} {usage.Replace(Environment.NewLine, " | ")} (generating={session.GenerationCancellation != null || session.IsProcessing})");
            ContextUsage = usage;
        }, DispatcherPriority.Background);
    }

    private void OnConversationStreamingUpdated(ConversationStreamingEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId) ||
            string.IsNullOrWhiteSpace(info.MessageId) ||
            !string.Equals(info.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyStreamingConversationUpdateToCurrentLocalSession(info));
    }

    private void OnConversationStreamEvent(ConversationStreamEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId) || info.StreamEvent == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // A compaction is shown on its own chat wherever that chat is, on screen or not:
            // a turn the goal scheduler started in a chat nobody is looking at compacts too,
            // and its spinner in the tree is the only place that can be seen.
            if (info.StreamEvent.Kind is "compaction_started" or "compaction_completed")
            {
                var compacting = FindSessionForStateId(info.StateId);
                if (compacting != null && !compacting.IsRemoteConversation && compacting.GenerationCancellation == null)
                {
                    ApplyObservedConversationStreamEvent(compacting, info.StreamEvent);
                }

                return;
            }

            var session = _currentChatSession;
            if (session == null ||
                session.IsRemoteConversation ||
                session.Context == null ||
                session.GenerationCancellation != null ||
                !IsSavedConversationStateForSession(session, info.StateId))
            {
                return;
            }

            ApplyObservedConversationStreamEvent(session, info.StreamEvent);
        });
    }

    private void OnConversationGenerationStatusChanged(ConversationGenerationStatusEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyConversationGenerationStatusToCurrentLocalSession(info));
    }

    private void ApplyConversationGenerationStatusToCurrentLocalSession(ConversationGenerationStatusEventInfo info)
    {
        var session = _currentChatSession;
        if (session == null ||
            session.IsRemoteConversation ||
            session.Context == null ||
            session.GenerationCancellation != null ||
            !IsSavedConversationStateForSession(session, info.StateId))
        {
            return;
        }

        if (!info.IsProcessing && session.GenerationCancellation != null)
        {
            return;
        }

        var statusText = string.IsNullOrWhiteSpace(info.StatusText)
            ? (info.IsProcessing ? "LLM busy" : "Ready")
            : info.StatusText;
        UpdateSessionStatus(session, statusText, info.IsProcessing);
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanStopGeneration));
        _sendMessageCommand?.NotifyCanExecuteChanged();
        _stopGenerationCommand?.NotifyCanExecuteChanged();

        if (!info.IsProcessing)
        {
            _ = ProcessQueueAfterCompletionAsync(session);
        }
    }

    private void ApplyStreamingConversationUpdateToCurrentLocalSession(ConversationStreamingEventInfo info)
    {
        // Observer-only path for persisted chunk updates. The active producer UI
        // receives protocol/provider deltas directly; applying persisted chunks to
        // that same session would race and overwrite the visible assistant bubble.
        var session = _currentChatSession;
        if (session == null ||
            session.Context == null ||
            session.GenerationCancellation != null ||
            !IsSavedConversationStateForSession(session, info.StateId))
        {
            return;
        }

        // Insert the user message bubble for remote observers. The local send path
        // adds this synchronously before streaming starts (Threads.cs), but remote
        // viewers never see the user's question because it only arrives via the
        // ConversationStreamingEventInfo pipeline. Add it once, then skip duplicates.
        if (!string.IsNullOrWhiteSpace(info.UserMessage))
        {
            var lastUserMsg = session.Messages.LastOrDefault(m =>
                string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Role, "You", StringComparison.OrdinalIgnoreCase));
            if (lastUserMsg == null ||
                !string.Equals(lastUserMsg.Content?.Trim(), info.UserMessage.Trim(), StringComparison.Ordinal))
            {
                session.Messages.Add(ChatMessage.UserMessage(info.UserMessage));
            }
        }

        var assistantMessage = GetOrCreateLocalStreamingAssistantMessage(session, info.MessageId);

        if (info.IsFinal)
        {
            assistantMessage.FlushStreamingContent();
            assistantMessage.Content = info.Content ?? string.Empty;
            assistantMessage.IsStreaming = false;
            _currentLocalStreamingMessage = null;
            _currentLocalStreamingMessageId = null;
        }
        else if (!string.IsNullOrEmpty(info.Delta))
        {
            assistantMessage.AppendStreamingContent(info.Delta);
            UpdateStreamingContextUsage(session);
        }

        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
        {
            OnRequestScrollToBottom();
        }
    }

    private ChatMessage GetOrCreateLocalStreamingAssistantMessage(ChatSessionState session, string messageId)
    {
        // Despite the historical "Local" name, this is not the normal local
        // machine chat send path. It is for observing saved streaming state.
        if (_currentLocalStreamingMessage != null &&
            (!string.Equals(_currentLocalStreamingMessageId, messageId, StringComparison.Ordinal) ||
             !ReferenceEquals(session.Messages.LastOrDefault(), _currentLocalStreamingMessage)))
        {
            _currentLocalStreamingMessage.IsStreaming = false;
            _currentLocalStreamingMessage = null;
            _currentLocalStreamingMessageId = null;
        }

        if (_currentLocalStreamingMessage == null)
        {
            _currentLocalStreamingMessage = GetOrCreateAssistantUiMessage(session);
            _currentLocalStreamingMessageId = messageId;
        }

        _currentLocalStreamingMessage.IsStreaming = true;
        return _currentLocalStreamingMessage;
    }

    private void ApplyObservedConversationStreamEvent(ChatSessionState session, RemoteConversationStreamEvent streamEvent)
    {
        switch (streamEvent.Kind)
        {
            case "compaction_started":
                SetSessionCompacting(session, true);
                break;

            case "compaction_completed":
                ReportCompaction(session, streamEvent);
                break;

            case "tool_call_started":
                AddToolActivityEntry(session, CreateToolCallActivityEntry(
                    streamEvent.ToolName ?? "unknown",
                    streamEvent.ToolArguments));
                break;

            case "tool_call_completed" when streamEvent.ToolResult != null:
                ApplyMusicPlaybackRequest(streamEvent.ToolName, streamEvent.ToolResult);
                OnTaskListToolResult(session, streamEvent.ToolName, streamEvent.ToolResult);
                AddToolActivityEntry(session, CreateToolResultActivityEntry(
                    streamEvent.ToolName ?? streamEvent.ToolResult.Title ?? "unknown",
                    streamEvent.ToolResult));
                break;

            case "tool_call_failed":
                {
                    var toolName = string.IsNullOrWhiteSpace(streamEvent.ToolName) ? "unknown" : streamEvent.ToolName;
                    var errorMessage = string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                        ? $"Tool error: {toolName}"
                        : $"Tool error: {toolName}: {streamEvent.ErrorMessage}";
                    session.Messages.Add(ChatMessage.ErrorMessage(errorMessage));
                    break;
                }

            case "assistant_response_rejected":
                if (_currentLocalStreamingMessage != null &&
                    _currentLocalStreamingMessage.IsStreaming &&
                    session.Messages.Contains(_currentLocalStreamingMessage))
                {
                    session.Messages.Remove(_currentLocalStreamingMessage);
                    _currentLocalStreamingMessage = null;
                    _currentLocalStreamingMessageId = null;
                }
                break;

            case "turn_incomplete":
                session.Messages.Add(ChatMessage.SystemMessage(
                    string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                        ? "The turn ended before the task was finished."
                        : streamEvent.ErrorMessage));
                break;

            case "role_response":
                if (_currentLocalStreamingMessage != null)
                {
                    _currentLocalStreamingMessage.IsStreaming = false;
                    _currentLocalStreamingMessage = null;
                    _currentLocalStreamingMessageId = null;
                }
                session.Messages.Add(ChatMessage.RoleAssistantMessage(
                    string.IsNullOrWhiteSpace(streamEvent.RoleName) ? "Role" : streamEvent.RoleName,
                    streamEvent.RoleText ?? string.Empty));
                break;

            case "streaming_loop_aborted":
                // The partial message stays — it shows what the model was stuck
                // on. This just explains why it stops mid-thought.
                session.Messages.Add(ChatMessage.ErrorMessage(
                    string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                        ? "The model was repeating itself and was stopped mid-response."
                        : streamEvent.ErrorMessage));
                break;
        }

        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
        {
            OnRequestScrollToBottom();
        }
    }

    /// <summary>
    /// Whether a saved copy that could not be merged should leave the visible chat alone.
    ///
    /// A live chat draws more bubbles than its saved copy does: a tool's status rows split one
    /// long assistant turn into many segments, where the saved copy draws that turn as a single
    /// bubble, and compaction removes older messages from the saved copy altogether. On
    /// 3 Oct 2026 a chat showing 34 rows was rebuilt from a saved copy that draws 4 when its
    /// owner came back from Settings - the job notices, the errors and the shape of the turn
    /// all went. A shorter saved copy has nothing the screen lacks, so the screen is kept; the
    /// remote-transcript path has always done the same. An empty one is a cleared chat and
    /// is still applied.
    /// </summary>
    private static bool ShouldKeepVisibleMessages(ChatSessionState session, IReadOnlyList<ChatMessage> incomingMessages)
    {
        if (session == null || incomingMessages == null)
        {
            AutomatonDebug.LogError($"[RECONCILE] ShouldKeepVisibleMessages: null arg session={session != null} incoming={incomingMessages != null}");
            return false;
        }

        if (incomingMessages.Count == 0)
        {
            AutomatonDebug.Log($"[RECONCILE] ShouldKeepVisibleMessages: no - the saved copy is empty (sessionKey={session.Key})");
            return false;
        }

        var syncableCount = CollectSyncablePositions(session.Messages).Count;
        var keep = incomingMessages.Count < syncableCount;
        AutomatonDebug.LogWarning(
            $"[RECONCILE] ShouldKeepVisibleMessages: {(keep ? "yes - keeping the visible messages" : "no")} (sessionKey={session.Key}, incomingCount={incomingMessages.Count}, syncableCount={syncableCount}, visibleCount={session.Messages.Count})");
        return keep;
    }

    private void ApplySavedConversationStateToCurrentLocalSession(string stateId, Core.Models.ConversationState savedState)
    {
        // Observer-only saved-state reconciliation. Active sends, including local
        // machine sends, use the protocol path and must not be rebuilt from their
        // own save notifications while a generation is active.
        var session = _currentChatSession;
        if (session == null ||
            session.IsRemoteConversation ||
            session.Context == null ||
            session.GenerationCancellation != null ||
            !IsSavedConversationStateForSession(session, stateId))
        {
            return;
        }

        session.UseRolesEnabled = savedState.UseRolesEnabled;
        session.ShowThinkingEnabled = savedState.ShowThinkingEnabled;
        session.ShowToolCallsEnabled = savedState.ShowToolCallsEnabled;
        session.CollapseThinkingEnabled = savedState.CollapseThinkingEnabled;
        session.CollapseToolCallsEnabled = savedState.CollapseToolCallsEnabled;
        session.SelectedProviderKey = string.IsNullOrWhiteSpace(savedState.SelectedProviderKey) ? null : savedState.SelectedProviderKey;
        session.SelectedModelId = string.IsNullOrWhiteSpace(savedState.SelectedModelId) ? null : savedState.SelectedModelId;
        session.ReasoningEffort = ReasoningEffortSettings.Normalize(savedState.ReasoningEffort);
        session.Verbosity = ResponseVerbosity.Normalize(savedState.Verbosity);
        session.ContextResyncPending = false;

        session.Context.SessionId = string.IsNullOrWhiteSpace(savedState.SessionId)
            ? session.Context.SessionId
            : savedState.SessionId;
        session.Context.MessageId = string.IsNullOrWhiteSpace(savedState.MessageId)
            ? session.Context.MessageId
            : savedState.MessageId;
        session.Context.Agent = string.IsNullOrWhiteSpace(savedState.Agent)
            ? session.Context.Agent
            : savedState.Agent;
        session.Context.Directory = string.IsNullOrWhiteSpace(savedState.Directory)
            ? session.Context.Directory
            : savedState.Directory;
        session.Context.Worktree = string.IsNullOrWhiteSpace(savedState.Worktree)
            ? session.Context.Worktree
            : savedState.Worktree;
        session.Context.ProjectId = savedState.ProjectId;
        session.Context.Messages = BuildContextMessagesForSavedState(session, savedState);
        RefreshSystemPromptIfSafe(session);

        var uiMessages = BuildRestoredMessagesFromSavedState(savedState, includeRestorationNotice: false);
        var merged = TryApplyRemoteMessagesWithoutReset(session, uiMessages);
        if (!merged && ShouldKeepVisibleMessages(session, uiMessages))
        {
            // What is on screen shows more than the saved copy draws, and replacing it would
            // only take things away. The model's context was set from the saved copy above.
        }
        else if (!merged)
        {
            // This path used to replace silently. A reset that arrived through the saved-state
            // restore therefore left no cause anywhere in the syslog - only the merge's own
            // "no alignment" line, with nothing saying a rebuild followed or why. Diagnose it
            // exactly as the remote-transcript path does.
            AutomatonDebug.LogWarning(
                $"[RECONCILE] restore path: preserved merge failed; replacing messages (sessionKey={session.Key}, incomingCount={uiMessages.Count}, existingCount={session.Messages.Count})");
            LogReconcileFallbackCause(session, uiMessages);
            session.Messages.ReplaceAll(uiMessages);
            AutomatonDebug.LogWarning(
                $"[RECONCILE] restore path: ReplaceAll applied (sessionKey={session.Key}, count={uiMessages.Count})");
        }

        session.IsLoaded = true;
        SetActiveChatUseRoles(session.UseRolesEnabled);
        SetActiveChatShowThinking(session.ShowThinkingEnabled);
        SetActiveChatShowToolCalls(session.ShowToolCallsEnabled);
        SetActiveChatCollapseThinking(session.CollapseThinkingEnabled);
        SetActiveChatCollapseToolCalls(session.CollapseToolCallsEnabled);
        SyncActiveChatReasoningEffort(session);
        SyncActiveChatVerbosity(session);
        SyncActiveTaskList(session);
        SyncChatWorkers(session);
        RefreshChatModelOptions(session);
        UpdateDisplayedModelName(session);
        UpdateSessionContextUsage(session);

        _currentLocalStreamingMessage = null;
        _currentLocalStreamingMessageId = null;

        if (IsAtBottom)
        {
            ShowScrollArrow = false;
            OnRequestScrollToBottom();
        }
    }

    private static Core.Models.ConversationState SnapshotConversationState(Core.Models.ConversationState state)
    {
        var json = JsonSerializer.Serialize(state);
        return JsonSerializer.Deserialize<Core.Models.ConversationState>(json) ?? new Core.Models.ConversationState
        {
            SessionId = state.SessionId,
            MessageId = state.MessageId,
            Agent = state.Agent,
            Directory = state.Directory,
            Worktree = state.Worktree,
            ProjectId = state.ProjectId,
            Messages = state.Messages.ToList(),
            CompressionSettings = state.CompressionSettings,
            UseRolesEnabled = state.UseRolesEnabled,
            ShowThinkingEnabled = state.ShowThinkingEnabled,
            ShowToolCallsEnabled = state.ShowToolCallsEnabled,
            CollapseThinkingEnabled = state.CollapseThinkingEnabled,
            CollapseToolCallsEnabled = state.CollapseToolCallsEnabled,
            SelectedProviderKey = state.SelectedProviderKey,
            SelectedModelId = state.SelectedModelId,
            ReasoningEffort = state.ReasoningEffort,
            Verbosity = state.Verbosity,
            LastSavedAt = state.LastSavedAt,
            Revision = state.Revision,
            Version = state.Version
        };
    }

    private static List<Message> BuildContextMessagesForSavedState(ChatSessionState session, Core.Models.ConversationState savedState)
    {
        var systemMessages = session.Context.Messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var savedSystemContents = savedState.Messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(message => message.Content)
            .ToList();

        if (systemMessages.Count == 0)
        {
            systemMessages = savedState.Messages
                .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            // This copy's system prompt is kept, but the saved state's compaction summary
            // is not this copy's to drop. The saved state is the conversation as the turn
            // left it: when it was compacted, its system message carries the summary of
            // everything that is no longer in the message list below. Keeping the bare
            // prompt here and then saving wrote that summary out of existence.
            var host = systemMessages[^1];
            var adopted = CompressionSupport.AdoptSummary(host.Content, savedSystemContents);
            if (!string.Equals(adopted, host.Content, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[Summaries] BuildContextMessagesForSavedState: took the saved state's compaction summary onto this session's system prompt (sessionKey={session.Key})");
                host.Content = adopted;
            }
        }

        return systemMessages
            .Concat(savedState.Messages.Where(message => !string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static bool IsSavedConversationStateForSession(ChatSessionState session, string savedStateId)
    {
        var normalizedSavedStateId = NormalizeConversationStateId(savedStateId);
        if (string.IsNullOrWhiteSpace(normalizedSavedStateId))
        {
            return false;
        }

        var candidateStateIds = new[]
        {
            session.PersistencePath,
            GetConversationStateId(session),
            session.ThreadId,
            session.RemoteThreadId,
            string.Equals(session.PersistencePath, "desktop-conversation-state.json", StringComparison.Ordinal)
                ? "desktop_default"
                : null
        };

        return candidateStateIds
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .Select(NormalizeConversationStateId)
            .Any(candidate => string.Equals(candidate, normalizedSavedStateId, StringComparison.Ordinal));
    }

    private static string NormalizeConversationStateId(string? stateId)
    {
        return (stateId ?? string.Empty).Trim().Replace('\\', '/');
    }



    private async Task SaveRemoteConversationStateAsync(ChatSessionState session)
    {
        if (_serviceProvider == null || session.RemoteDevice == null)
        {
            return;
        }

        try
        {
            var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            var result = await remoteSessionService.QueryAsync(
            session.RemoteDevice.DeviceId,
            session.RemoteDevice.DeviceName,
            new SessionInputBody
            {
                Kind = SessionInputBody.KindConversationConfigure,
                StateId = GetConversationStateId(session),
                DisplayName = GetConversationDisplayName(session),
                FallbackWorkingDirectory = GetConversationFallbackWorkingDirectory(session),
                UseRolesEnabled = session.UseRolesEnabled,
                ShowThinkingEnabled = session.ShowThinkingEnabled,
                ShowToolCallsEnabled = session.ShowToolCallsEnabled,
                CollapseThinkingEnabled = session.CollapseThinkingEnabled,
                CollapseToolCallsEnabled = session.CollapseToolCallsEnabled,
                SelectedProviderKey = session.SelectedProviderKey ?? string.Empty,
                SelectedModelId = session.SelectedModelId ?? string.Empty,
                ReasoningEffort = session.ReasoningEffort ?? string.Empty,
                Verbosity = session.Verbosity ?? string.Empty
            },
            recordInSession: false,
            cancellationToken: cancellationTokenSource.Token);

            if (!result.Success)
            {
                return;
            }

            var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output);
            if (transcript != null)
            {
                ApplyRemoteTranscriptToSession(session, transcript, GetConversationDisplayName(session));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to sync remote conversation settings: {ex.Message}");
        }
    }


    /// <summary>
    /// Whether the host on this machine is in the middle of a turn for this chat. Asked of the
    /// host itself rather than read off this side's busy flag, which is a display of the same
    /// fact and has been wrong before.
    /// </summary>
    private bool IsHostTurnRunning(ChatSessionState session)
    {
        var host = _serviceProvider?.GetService<RemoteSessionService>() ?? RemoteSessionService.Current;
        if (host == null)
        {
            return false;
        }

        return host.IsGenerationActive(session.PersistencePath)
            || host.IsGenerationActive(GetConversationStateId(session));
    }

    private async Task SaveConversationStateAsync(ChatSessionState? session, bool updateMetadata = true)
    {
        if (session == null)
        {
            return;
        }

        if (session.IsRemoteConversation)
        {
            await SaveRemoteConversationStateAsync(session);
            return;
        }

        if (session.PersistenceService == null || session.Context == null)
        {
            return;
        }

        if (updateMetadata)
        {
            UpdateSessionMetadata(session);
        }

        var state = new Core.Models.ConversationState
        {
            SessionId = session.Context.SessionId,
            MessageId = session.Context.MessageId,
            Agent = session.Context.Agent,
            Directory = session.Context.Directory,
            Worktree = session.Context.Worktree,
            Messages = session.Context.Messages.ToList(),
            CompressionSettings = _compressionSettings,
            UseRolesEnabled = session.UseRolesEnabled,
            ShowThinkingEnabled = session.ShowThinkingEnabled,
            ShowToolCallsEnabled = session.ShowToolCallsEnabled,
            CollapseThinkingEnabled = session.CollapseThinkingEnabled,
            CollapseToolCallsEnabled = session.CollapseToolCallsEnabled,
            SelectedProviderKey = session.SelectedProviderKey,
            SelectedModelId = session.SelectedModelId,
            ReasoningEffort = session.ReasoningEffort,
            Verbosity = session.Verbosity,
            Revision = session.RemoteConversationRevision,
            Version = 1
        };

        // A stopped turn leaves this side behind the host, which kept the partial reply. Write
        // the settings columns but not the messages: rewriting those from a stale list would
        // prune the host's rows, which is exactly how a stopped turn used to vanish on the way
        // out of the thread. The next load or transcript reconciliation clears the flag.
        if (session.ContextResyncPending)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] SaveConversationStateAsync: context resync pending for {session.Key}, saving metadata only ({session.Context.Messages.Count} local messages held back)");
            session.PersistenceService.UpdateMetadataOnly(state);
            return;
        }

        // A turn is running for this chat. The host that runs it holds the conversation as it
        // really is - every tool call and reply since the turn began - and this copy was last
        // brought up to date before it started. Saving the messages from here, which leaving
        // the chat or closing the app both do, replaced a 79-message turn in progress with the
        // 3 messages this side knew about. The host writes its own copy when the turn ends.
        if (IsHostTurnRunning(session))
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] SaveConversationStateAsync: a turn is running for {session.Key}, saving metadata only ({session.Context.Messages.Count} local messages held back)");
            session.PersistenceService.UpdateMetadataOnly(state);
            return;
        }

        // A chat is opened showing its latest 100 messages, with the rest behind "load more".
        // This copy is then a window onto the conversation, not the conversation, and saving
        // its message list would delete every stored message outside the window - which is
        // what happened: opening a long chat and touching anything that saves cut it to its
        // last 100 messages, with no summary of what went and nothing said. The host owns the
        // messages; a partial copy writes the settings and leaves them alone.
        if (session.HasOlderMessages)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] SaveConversationStateAsync: {session.Key} holds {session.RemoteLoadedCount} of {session.RemoteTotalMessageCount} messages, saving metadata only so the rest are not pruned");
            session.PersistenceService.UpdateMetadataOnly(state);
            return;
        }

        var success = await session.PersistenceService.SaveStateAsync(state);

        // A save is when a new compaction summary reaches the store, so it is when a
        // Summaries node can first appear or its count change. Debounced.
        ScheduleSummaryNodeRefresh();

        if (!success)
        {
            session.Messages.Add(ChatMessage.SystemMessage("Warning: Failed to save conversation state"));
        }
    }

    public async Task<string?> GetCurrentConversationJsonAsync()
    {
        AutomatonDebug.Log("MainWindowViewModel.GetCurrentConversationJsonAsync: Entry");

        var session = _currentChatSession;
        if (session == null)
        {
            AutomatonDebug.Log("MainWindowViewModel.GetCurrentConversationJsonAsync: Exiting - no current session");
            return null;
        }

        if (session.PersistenceService == null)
        {
            AutomatonDebug.Log("MainWindowViewModel.GetCurrentConversationJsonAsync: Exiting - session has no PersistenceService");
            return null;
        }

        try
        {
            var state = await session.PersistenceService.LoadStateAsync();
            if (state == null)
            {
                AutomatonDebug.Log("MainWindowViewModel.GetCurrentConversationJsonAsync: Exiting - LoadStateAsync returned null");
                return null;
            }

            var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            AutomatonDebug.Log($"MainWindowViewModel.GetCurrentConversationJsonAsync: Exiting - serialized {json.Length} chars");
            return json;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindowViewModel.GetCurrentConversationJsonAsync: Failed - {ex.Message}");
            return null;
        }
    }

}
