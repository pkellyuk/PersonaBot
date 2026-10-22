using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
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
    // SESSION MANAGEMENT METHODS
    // ============================================================================

        private async Task ApplyAutomationStateForActiveThreadAsync(bool showErrors)
        {
            if (_activeChatThread == null || _automatonControlService == null)
            {
                return;
            }

            if (_activeChatThread.IsAutomationEnabled != ActiveThreadAutomationEnabled)
            {
                _activeChatThread.IsAutomationEnabled = ActiveThreadAutomationEnabled;
            }

            if (ActiveThreadAutomationEnabled)
            {
                if (!_automatonControlService.GetStatus().IsRunning)
                {
                    await ToggleThreadAutomationAsync(true);
                }
                else
                {
                    UpdateAutomationLoopTimerState();
                }
            }
            else
            {
                await StopAutomationForCurrentThreadAsync(showErrors);
            }
        }

        private void SetActiveChatUseRoles(bool value)
        {
            _suppressUseRolesToggleChange = true;
            ActiveChatUseRoles = value;
            _suppressUseRolesToggleChange = false;
        }

        private void SetActiveThreadAutomationToggle(bool value)
        {
            _suppressAutomationToggleChange = true;
            ActiveThreadAutomationEnabled = value;
            _suppressAutomationToggleChange = false;
        }

        private void SetActiveThreadDreamToggle(bool value)
        {
            _suppressDreamToggleChange = true;
            ActiveThreadDreamEnabled = value;
            _suppressDreamToggleChange = false;
        }

        private async Task ApplyDreamStateForActiveThreadAsync(bool showErrors)
        {
            if (_activeChatThread == null || _dreamControlService == null)
            {
                return;
            }

            if (_activeChatThread.IsDreamEnabled != ActiveThreadDreamEnabled)
            {
                _activeChatThread.IsDreamEnabled = ActiveThreadDreamEnabled;
            }

            if (ActiveThreadDreamEnabled)
            {
                if (!_dreamControlService.GetStatus().IsRunning)
                {
                    await ToggleThreadDreamAsync(true, injectImmediately: false);
                }
                else
                {
                    UpdateDreamLoopTimerState();
                }
            }
            else
            {
                await StopDreamForCurrentThreadAsync(showErrors);
            }
        }

        private bool TryGetProjectThreadForSession(ChatSessionState session, out Project project, out ChatThread thread)
        {
            project = null!;
            thread = null!;

            if (!session.Key.StartsWith("project:", StringComparison.Ordinal) || ProjectsViewModel == null)
            {
                return false;
            }

            foreach (var candidateProject in ProjectsViewModel.Projects)
            {
                foreach (var candidateThread in candidateProject.Threads)
                {
                    if (GetProjectSessionKey(candidateProject, candidateThread) != session.Key)
                    {
                        continue;
                    }

                    project = candidateProject;
                    thread = candidateThread;
                    return true;
                }
            }

            return false;
        }

        private void UpdateSessionMetadata(ChatSessionState session)
        {
            if (!TryGetProjectThreadForSession(session, out var project, out var thread))
            {
                return;
            }

            thread.LastModifiedAt = DateTime.UtcNow;
            project.LastModifiedAt = DateTime.UtcNow;

            var firstUserMessage = session.Context.Messages
                .FirstOrDefault(message => message.Role == "user" && !string.IsNullOrWhiteSpace(message.Content))
                ?.Content
                ?.Trim();

            if (string.IsNullOrWhiteSpace(firstUserMessage))
            {
                return;
            }

            if (thread.Name.StartsWith("Chat ", StringComparison.Ordinal) ||
                thread.Name.Equals("New Chat", StringComparison.Ordinal))
            {
                const int maxNameLength = 48;
                thread.Name = firstUserMessage.Length > maxNameLength
                    ? firstUserMessage[..maxNameLength] + "..."
                    : firstUserMessage;
            }

            if (ReferenceEquals(session, _currentChatSession))
            {
                ActiveProjectName = project.Name;
                ActiveThreadName = thread.Name;
                ActiveConversationPath = project.FolderPath;
                RebuildProjectsMenu();
            }
        }

        private async Task SaveStateAfterMessageAsync(ChatSessionState session)
        {
            await SaveConversationStateAsync(session);

            if (ProjectsViewModel != null)
            {
                await ProjectsViewModel.PersistAsync();
            }
        }

        private static int? TryGetConversationStateMessageCount(string stateJson)
        {
            try
            {
                using var document = JsonDocument.Parse(stateJson);
                if (!document.RootElement.TryGetProperty("messages", out var messages) &&
                    !document.RootElement.TryGetProperty("Messages", out messages))
                {
                    return null;
                }

                return messages.ValueKind == JsonValueKind.Array ? messages.GetArrayLength() : null;
            }
            catch
            {
                return null;
            }
        }

        private ConversationLoadEstimate EstimateConversationLoad(ChatSessionState session)
        {
            var estimatedCount = Math.Max(session.Context?.Messages.Count ?? 0, session.Messages.Count);
            var isLargeByStateSize = false;

            try
            {
                var stateId = GetConversationStateId(session);
                var row = ConfigDatabase.Instance.Query(@"
                    SELECT State
                    FROM ConversationState
                    WHERE Id = @StateId OR Id = @PersistencePath
                    ORDER BY CASE WHEN Id = @StateId THEN 0 ELSE 1 END
                    LIMIT 1",
                    new Microsoft.Data.Sqlite.SqliteParameter("@StateId", stateId),
                    new Microsoft.Data.Sqlite.SqliteParameter("@PersistencePath", session.PersistencePath))
                    .FirstOrDefault();

                if (row?["State"] is string stateJson)
                {
                    estimatedCount = Math.Max(estimatedCount, TryGetConversationStateMessageCount(stateJson) ?? 0);
                    if (stateJson.Length >= LargeConversationLoadStateBytesThreshold)
                    {
                        isLargeByStateSize = true;
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Failed to estimate conversation message count: {ex.Message}");
            }

            return new ConversationLoadEstimate(
                estimatedCount >= LargeConversationLoadMessageThreshold || isLargeByStateSize,
                estimatedCount > 0 ? estimatedCount : null);
        }

        private async Task<bool> BeginConversationLoadingNotificationIfLargeAsync(ChatSessionState session, string threadName)
        {
            var estimate = EstimateConversationLoad(session);
            if (!estimate.IsLarge)
            {
                return false;
            }

            await BeginConversationLoadingNotificationAsync(threadName, estimate.MessageCount);
            await Task.Delay(75);
            return true;
        }

        private void OnSessionMessagesCollectionChanged(ChatSessionState session, NotifyCollectionChangedEventArgs e)
        {
            if (ReferenceEquals(session, _currentChatSession))
            {
                RefreshChatDirectorContext();
            }

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var message in session.Messages)
                {
                    ApplySessionDisplaySettings(session, message);
                }

                return;
            }

            if (e.NewItems == null)
            {
                return;
            }

            foreach (var message in e.NewItems.OfType<ChatMessage>())
            {
                ApplySessionDisplaySettings(session, message);
            }
        }

        private static void ApplySessionDisplaySettings(ChatSessionState session, ChatMessage message)
        {
            message.UpdateMessagePartVisibilitySettings(
                session.ShowThinkingEnabled,
                session.ShowToolCallsEnabled,
                session.CollapseThinkingEnabled,
                session.CollapseToolCallsEnabled);
        }

        private Task SaveSessionBeforeSwitchAsync(ChatSessionState? session)
        {
            if (session == null)
            {
                return Task.CompletedTask;
            }

            if (session.IsRemoteConversation)
            {
                SaveConversationStateAsync(session, updateMetadata: false).FireAndForget();
                return Task.CompletedTask;
            }

            return SaveConversationStateAsync(session, updateMetadata: false);
        }

        private async Task SwitchToProjectThreadAsync(Project project, ChatThread thread)
        {
            await SaveSessionBeforeSwitchAsync(_currentChatSession);

            _activeProject = project;
            _activeChatThread = thread;
            // Don't update LastModifiedAt here - only update when content changes (message sent)
            // This prevents threads from jumping to the top when simply clicking to view them
            _activeProject.ActiveThread = thread;
            // Don't update project LastModifiedAt here either - only when content changes

            var sessionKey = GetProjectSessionKey(project, thread);
            var session = GetOrCreateSession(sessionKey, project.FolderPath, thread.StateFilePath, project, thread.Id);

            // Bind before the transcript loads: loading routes through GetConversationRoute
            // too, so the host has to be chosen first or the first load goes to this device.
            await EnsureHeadlessHostAsync(session, thread);

            var loadingNotificationShown = await BeginConversationLoadingNotificationIfLargeAsync(session, thread.Name);

            try
            {
                SetCurrentSession(session);

                AutomatonDebug.Log($"[MainWindowViewModel] SwitchToProjectThreadAsync: sessionKey={sessionKey}, IsLoaded={session.IsLoaded}, Messages.Count={session.Messages.Count}");

                // Always attempt to load saved state to handle app restart restoration
                // The LoadConversationTranscriptAsync method checks IsLoaded internally to avoid redundant loads
                var loaded = await LoadConversationTranscriptAsync(session, thread.Name, suppressLoadingDialog: loadingNotificationShown);
                if (!loaded && session.Messages.Count <= 1) // Only show message if no conversation was restored (only system message)
                {
                    AddSystemMessage($"Opened thread '{thread.Name}' for project '{project.Name}'.");
                }
                SetActiveChatUseRoles(session.UseRolesEnabled);
                SetActiveChatShowThinking(session.ShowThinkingEnabled);
                SetActiveChatShowToolCalls(session.ShowToolCallsEnabled);
                SetActiveChatCollapseThinking(session.CollapseThinkingEnabled);
                SetActiveChatCollapseToolCalls(session.CollapseToolCallsEnabled);
                SyncActiveChatReasoningEffort(session);
                SyncActiveChatVerbosity(session);
                SyncActiveTaskList(session);
                SyncChatWorkers(session);

                // Update _compressionSettings before RefreshChatModelOptions so the correct
                // provider's MaxContextTokens is used when computing context usage display
                var config = LoadCurrentAppConfig();
                if (config != null && _llmConfig != null)
                {
                    var selection = ResolveSessionChatModelSelection(config, session, out _);
                    _llmConfig.Model = selection.ModelId;
                    _llmConfig.Provider = selection.ProviderKey;
                    _llmConfig.ContextLimitTokens = selection.ProviderConfig.MaxContextTokens ?? config.Llm.ContextLimitTokens;
                    _compressionSettings = BuildCompressionSettings(_llmConfig, selection.ProviderConfig);
                }

                RefreshChatModelOptions(session);

                if (ProjectsViewModel != null)
                {
                    await ProjectsViewModel.PersistAsync();
                }

                IsProjectThreadActive = true;
                ActiveProjectName = project.Name;
                ActiveThreadName = thread.Name;
                ActiveConversationPath = project.FolderPath;
                SetActiveThreadAutomationToggle(thread.IsAutomationEnabled);
                SetActiveThreadDreamToggle(thread.IsDreamEnabled);
                UpdateSessionStatus(session, $"Thread: {project.Name} / {thread.Name}", session.IsProcessing);
                UpdateSessionContextUsage(session);
                await ApplyAutomationStateForActiveThreadAsync(false);
                await ApplyDreamStateForActiveThreadAsync(false);
                UpdateAutomationLoopTimerState();
                UpdateDreamLoopTimerState();
                AutomatonDebug.Log($"[MainWindowViewModel] Switched to project thread: {project.Name} / {thread.Name}, Messages restored: {session.Messages.Count}");
            }
            finally
            {
                if (loadingNotificationShown)
                {
                    CloseCompactionNotification();
                }
            }
        }

        private async Task SwitchToWelcomeAsync(bool selectMenuItem = true)
        {
            if (_currentChatSession != null && !_currentChatSession.IsRemoteConversation)
            {
                await SaveConversationStateAsync(_currentChatSession, updateMetadata: false);
            }

            CancelReplySuggestion(_currentChatSession, "left the chat for the welcome page");
            _activeProject = null;
            _activeChatThread = null;
            _currentChatSession = null;
            _ = RefreshChatCalendarAsync();
            NotifyWebUiSessionChanged();
            _context = null;
            _persistenceService = null;
            _generationCancellation = null;

            if (selectMenuItem)
            {
                SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
            }

            IsProjectThreadActive = false;
            ActiveProjectName = "Welcome";
            ActiveThreadName = "Start Here";
            ActiveConversationPath = _workingDirectory;
            SetActiveThreadAutomationToggle(false);
            SetActiveThreadDreamToggle(false);
            SetActiveChatUseRoles(false);
            SetActiveChatShowThinking(false);
            SetActiveChatShowToolCalls(false);
            SetActiveChatCollapseThinking(false);
            SetActiveChatCollapseToolCalls(false);
            ClearChatModelOptions();
            SetCurrentChatMenuItem(null);
            StatusText = "Ready";
            IsProcessing = false;
            ContextUsage = "Context: 0 tokens";
            IsAtBottom = true;
            ShowScrollArrow = false;
            UpdateAutomationLoopTimerState();
            UpdateDreamLoopTimerState();
            OnPropertyChanged(nameof(Messages));
            OnPropertyChanged(nameof(CurrentSessionScrollOffsetY));
            OnPropertyChanged(nameof(HasOlderMessages));
            OnPropertyChanged(nameof(OlderMessageDisplayText));
            UpdateQueueUi();
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsInputEnabled));
            OnPropertyChanged(nameof(CanStopGeneration));
            OnPropertyChanged(nameof(CanUseRolesForCurrentChat));
            OnPropertyChanged(nameof(CanShowUiControlsForCurrentChat));
            OnPropertyChanged(nameof(CanSelectChatModel));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();
        }

        private static string GetProjectSessionKey(Project project, ChatThread thread)
        {
            return $"project:{project.Id}:thread:{thread.Id}";
        }

        private static string GetWorkspaceSessionKey()
        {
            return "workspace";
        }

        private void UpdateSessionContextUsage(ChatSessionState session)
        {
            if (session == null)
            {
                AutomatonDebug.LogWarning("[UpdateSessionContextUsage] session is null, nothing to update");
                return;
            }

            if (session.Context?.Messages == null)
            {
                AutomatonDebug.LogWarning($"[ContextUsage] {session.Key}: no context messages to measure, leaving the figure unchanged");
                return;
            }

            // The owning process has already reported this conversation's real figure, so the
            // local copy - which the protocol path never fills - must not overwrite it. Push
            // the reported value at the display instead of recomputing a smaller one.
            if (session.ContextUsageFromHost)
            {
                LogContextUsageChange(
                    session,
                    session.ContextUsage,
                    $"[ContextUsage] {session.Key}: host-reported {FormatUsageForLog(session.ContextUsage)} (isRemote={session.IsRemoteConversation}, localCopy={session.Context.Messages.Count} messages, not measured)");
                if (ReferenceEquals(session, _currentChatSession))
                {
                    ContextUsage = session.ContextUsage;
                }

                return;
            }

            // The reply currently streaming in is not in Context.Messages yet - it only lands
            // there when the turn finishes. Counting it separately is what makes the number
            // climb while the model is talking instead of jumping at the end.
            var streamingTokens = EstimateStreamingTokens(session);
            var settledTokens = ConversationContextCompressor.EstimateTokens(session.Context.Messages);
            var tokenCount = settledTokens + streamingTokens;
            var maxContextTokens = _compressionSettings?.ContextLimitTokens;
            var percentUsed = maxContextTokens.HasValue && maxContextTokens > 0
                ? (int)Math.Round((double)tokenCount / maxContextTokens.Value * 100)
                : 0;
            session.ContextUsage = maxContextTokens.HasValue && maxContextTokens > 0
                ? $"Context: {tokenCount} tokens{Environment.NewLine}Max: {maxContextTokens}  {percentUsed}%"
                : $"Context: {tokenCount} tokens";

            // Every input to the figure, so a wrong number can be attributed without guesswork:
            // which chat, how much is settled context against streamed text, how many messages
            // the local copy holds (one means the turn runs elsewhere and this estimate is the
            // wrong instrument), and how many tool entries were deliberately left out.
            LogContextUsageChange(
                session,
                session.ContextUsage,
                $"[ContextUsage] {session.Key}: local estimate tokens={tokenCount} (settled={settledTokens}, streaming={streamingTokens}, toolEntriesNotCounted={CountStreamingToolEntries(session)}), max={maxContextTokens}, percent={percentUsed}, contextMessages={session.Context.Messages.Count}, isRemote={session.IsRemoteConversation}");

            if (ReferenceEquals(session, _currentChatSession))
            {
                ContextUsage = session.ContextUsage;
                ContextUsageBadgeText = maxContextTokens.HasValue && maxContextTokens > 0
                    ? $"{Math.Clamp(percentUsed, 0, 999)}%"
                    : "0%";
            }
        }

        /// <summary>
        /// Writes a context-usage line only when the figure has actually moved. The figure is
        /// recalculated on every streaming batch, so logging unconditionally drowns the log in
        /// identical lines and pushes the interesting transitions out of reach.
        /// </summary>
        private static void LogContextUsageChange(ChatSessionState session, string usage, string message)
        {
            if (string.Equals(session.LastLoggedContextUsage, usage, StringComparison.Ordinal))
            {
                return;
            }

            session.LastLoggedContextUsage = usage;
            AutomatonDebug.Log(message);
        }

        private static string FormatUsageForLog(string? usage)
        {
            return (usage ?? string.Empty).Replace(Environment.NewLine, " | ");
        }

        /// <summary>
        /// Tool entries on the reply still streaming in. Logged rather than counted: they hold
        /// the untruncated output shown on screen, not what the context receives, so counting
        /// them once put a single turn at 511,000 tokens against a 100,000 window.
        /// </summary>
        private static int CountStreamingToolEntries(ChatSessionState session)
        {
            var streaming = session.Messages?.LastOrDefault(message => message.IsStreaming);
            return streaming?.ToolEntries?.Count ?? 0;
        }

        /// <summary>
        /// Refreshes the context figure mid-turn. Remote conversations are skipped on purpose:
        /// their number belongs to the device doing the work and arrives with the transcript,
        /// so recomputing it from this side's partial copy would display a smaller number than
        /// the truth.
        /// </summary>
        private void UpdateStreamingContextUsage(ChatSessionState session)
        {
            if (session == null || session.IsRemoteConversation)
            {
                return;
            }

            UpdateSessionContextUsage(session);
        }

        /// <summary>
        /// The estimate for the assistant message still being streamed into this session, or
        /// zero when nothing is in flight. Thinking text counts too: the provider surfaces it
        /// into the same delta stream, and it occupies the same context.
        /// </summary>
        private static int EstimateStreamingTokens(ChatSessionState session)
        {
            if (session?.Messages == null)
            {
                return 0;
            }

            var streaming = session.Messages.LastOrDefault(message => message.IsStreaming);
            if (streaming == null)
            {
                return 0;
            }

            // Mirrors what the settled estimate will charge for this message once it lands in
            // the context: a flat per-message overhead, the role string, and the text. Without
            // the role the count would drop by a few tokens the moment the reply finished,
            // which reads as a glitch.
            //
            // The bubble's tool entries are deliberately not counted. They hold the untruncated
            // output the user reads, while the context gets the sanitized copy, so charging the
            // entries measured the transcript on screen rather than the model's context - one
            // long turn reached 511,000 tokens against a 100,000 window. Where the turn runs in
            // the conversation service, that process reports the real figure and this estimate
            // is not consulted at all.
            return CompressionSupport.MessageOverheadTokens
                + CompressionSupport.EstimateTextTokens("assistant")
                + CompressionSupport.EstimateTextTokens(streaming.Content);
        }

        private MenuItemModel? FindMenuItemForSession(string sessionKey)
        {
            foreach (var menuItem in EnumerateMenuItems(MenuItems))
            {
                if (menuItem.ViewType == "ProjectThread" && menuItem.Thread != null)
                {
                    var expectedKey = GetProjectSessionKey(menuItem.Project!, menuItem.Thread);
                    if (expectedKey == sessionKey)
                    {
                        return menuItem;
                    }
                }

                if (menuItem.ViewType == "RemoteConversation" &&
                    menuItem.Device != null &&
                    !string.IsNullOrWhiteSpace(menuItem.RemoteThreadId))
                {
                    var expectedKey = GetRemoteConversationSessionKey(menuItem.Device, menuItem.RemoteThreadId);
                    if (expectedKey == sessionKey)
                    {
                        return menuItem;
                    }
                }
            }

            return null;
        }

        private void UpdateSessionStatus(ChatSessionState session, string statusText, bool isProcessing)
        {
            var previousIsProcessing = session.IsProcessing;
            var previousStatus = session.StatusText;
            AutomatonDebug.Log($"[REMOTE_BUSY] UpdateSessionStatus: ENTRY sessionKey={session.Key} isRemote={session.IsRemoteConversation} remoteDeviceId={session.RemoteDevice?.DeviceId} remoteThreadId={session.RemoteThreadId} threadId={session.ThreadId} prevIsProcessing={previousIsProcessing} -> newIsProcessing={isProcessing} prevStatus='{previousStatus}' -> newStatus='{statusText}'");

            session.StatusText = statusText;
            session.IsProcessing = isProcessing;
            if (previousIsProcessing && !isProcessing)
            {
                OnLiveVoiceReplyFinished(session);
            }

            // A turn that has ended is not compacting, whether or not its completion arrived.
            if (!isProcessing)
            {
                SetSessionCompacting(session, false);
            }

            // Update the corresponding menu item's IsProcessing state
            var menuItem = FindMenuItemForSession(session.Key);
            AutomatonDebug.Log($"[REMOTE_BUSY] UpdateSessionStatus: FindMenuItemForSession({session.Key}) -> {(menuItem == null ? "NULL" : $"label='{menuItem.Label}' viewType={menuItem.ViewType}")}");
            menuItem?.SetIsProcessing(isProcessing);

            if (!ReferenceEquals(session, _currentChatSession))
            {
                return;
            }

            StatusText = statusText;
            IsProcessing = isProcessing;
        }

        private void SetCurrentSession(ChatSessionState session)
        {
            // A half-stepped history draft belongs to the chat being left, never to the
            // one being entered - reset it so the next up-press starts fresh here.
            if (!ReferenceEquals(_currentChatSession, session) && _currentChatSession != null)
            {
                ResetInputHistoryNavigation(_currentChatSession.Key);
                CancelReplySuggestion(_currentChatSession, "switched to another chat");
            }

            OnLiveVoiceChatSwitched(session);
            _currentChatSession = session;
            _ = RefreshChatCalendarAsync();
            NotifyWebUiSessionChanged();
            _context = session.Context;
            _persistenceService = session.PersistenceService;
            _generationCancellation = session.GenerationCancellation;
            IsProcessing = session.IsProcessing;
            IsCompacting = session.IsCompacting;
            StatusText = session.StatusText;
            ContextUsage = session.ContextUsage;
            IsAtBottom = session.IsAtBottom;
            ShowScrollArrow = session.ShowScrollArrow;
            ShowScrollUpArrow = session.ShowScrollUpArrow;
            SetActiveChatUseRoles(session.UseRolesEnabled);
            SetActiveChatShowThinking(session.ShowThinkingEnabled);
            SetActiveChatShowToolCalls(session.ShowToolCallsEnabled);
            SetActiveChatCollapseThinking(session.CollapseThinkingEnabled);
            SetActiveChatCollapseToolCalls(session.CollapseToolCallsEnabled);
            SyncActiveChatReasoningEffort(session);
            SyncActiveChatVerbosity(session);
            SyncActiveTaskList(session);
            SyncChatWorkers(session);

            // Update _compressionSettings for non-remote sessions before RefreshChatModelOptions
            // This ensures UpdateSessionContextUsage has correct maxContextTokens
            if (!session.IsRemoteConversation && !session.IsReadOnly)
            {
                var config = LoadCurrentAppConfig();
                if (config != null && _llmConfig != null)
                {
                    var selection = ResolveSessionChatModelSelection(config, session, out _);
                    _llmConfig.Model = selection.ModelId;
                    _llmConfig.Provider = selection.ProviderKey;
                    _llmConfig.ContextLimitTokens = selection.ProviderConfig.MaxContextTokens ?? config.Llm.ContextLimitTokens;
                    _compressionSettings = BuildCompressionSettings(_llmConfig, selection.ProviderConfig);
                }
            }

            ReprocessChatHistory();
            RefreshChatModelOptions(session);

            // Sync the IsProcessing state to the current chat menu item
            var menuItem = FindMenuItemForSession(session.Key);
            SetCurrentChatMenuItem(menuItem);

            OnPropertyChanged(nameof(Messages));
            OnPropertyChanged(nameof(CurrentSessionScrollOffsetY));
            OnPropertyChanged(nameof(HasOlderMessages));
            OnPropertyChanged(nameof(OlderMessageDisplayText));
            UpdateQueueUi();
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsInputEnabled));
            OnPropertyChanged(nameof(CanStopGeneration));
            OnPropertyChanged(nameof(CanUseRolesForCurrentChat));
            OnPropertyChanged(nameof(CanShowUiControlsForCurrentChat));
            OnPropertyChanged(nameof(CanSelectChatModel));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();

            if (!session.IsRemoteConversation && !session.IsReadOnly)
            {
                EnsureChatModelAppliedAsync(session).FireAndForget();
            }

            OnPropertyChanged(nameof(ChatComposerWatermark));

            // The global permission override may have changed in Settings since the label was drawn.
            OnPropertyChanged(nameof(PermissionModeLabel));
        }

        private async Task ReloadCurrentChatAsync()
        {
            await ReloadCurrentChatAsync(forceRefresh: true);
        }

        private async Task ReloadCurrentChatAsync(bool forceRefresh, string? projectId = null, string? threadId = null)
        {
            if (_currentChatSession == null)
            {
                return;
            }

            if (_currentChatSession.IsRemoteConversation &&
                _currentChatSession.RemoteDevice != null &&
                !string.IsNullOrWhiteSpace(_currentChatSession.RemoteThreadId))
            {
                await LoadConversationTranscriptAsync(
                    _currentChatSession,
                    GetConversationDisplayName(_currentChatSession),
                    forceRefresh: true,
                    suppressLoadingDialog: true,
                    preserveVisibleMessages: true);
                return;
            }

            var activeProject = ResolveProjectForReload(projectId ?? _activeProject?.Id);
            var activeThread = ResolveThreadForReload(activeProject, threadId ?? _activeChatThread?.Id);

            if (activeProject != null && activeThread != null)
            {
                if (forceRefresh)
                {
                    await ReloadProjectThreadFromDiskAsync(activeProject, activeThread);
                }
                else
                {
                    await SwitchToProjectThreadAsync(activeProject, activeThread);
                }
                return;
            }

            // Fallback: reload workspace chat
            if (forceRefresh)
            {
                await ReloadWorkspaceChatFromDiskAsync();
            }
            else
            {
                await SwitchToWorkspaceChatAsync();
            }
        }

        private Project? ResolveProjectForReload(string? projectId)
        {
            if (ProjectsViewModel == null)
            {
                return _activeProject;
            }

            return string.IsNullOrWhiteSpace(projectId)
                ? _activeProject
                : ProjectsViewModel.Projects.FirstOrDefault(project => string.Equals(project.Id, projectId, StringComparison.OrdinalIgnoreCase)) ?? _activeProject;
        }

        private static ChatThread? ResolveThreadForReload(Project? project, string? threadId)
        {
            if (project == null || string.IsNullOrWhiteSpace(threadId))
            {
                return null;
            }

            return project.Threads.FirstOrDefault(thread => string.Equals(thread.Id, threadId, StringComparison.OrdinalIgnoreCase));
        }

        private async Task ReloadProjectThreadFromDiskAsync(Project project, ChatThread thread)
        {
            _activeProject = project;
            _activeChatThread = thread;
            project.ActiveThread = thread;

            var sessionKey = GetProjectSessionKey(project, thread);
            var session = GetOrCreateSession(sessionKey, project.FolderPath, thread.StateFilePath, project, thread.Id);
            ResetLocalSessionForReload(session, project);
            SetCurrentSession(session);

            var loaded = await LoadSavedConversationStateAsync(session);
            if (!loaded && session.Messages.Count == 0)
            {
                AddSystemMessage($"Opened thread '{thread.Name}' for project '{project.Name}'.");
            }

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

            IsProjectThreadActive = true;
            ActiveProjectName = project.Name;
            ActiveThreadName = thread.Name;
            ActiveConversationPath = project.FolderPath;
            SetActiveThreadAutomationToggle(thread.IsAutomationEnabled);
            SetActiveThreadDreamToggle(thread.IsDreamEnabled);
            UpdateSessionStatus(session, $"Thread: {project.Name} / {thread.Name}", session.IsProcessing);
            UpdateSessionContextUsage(session);
            await ApplyAutomationStateForActiveThreadAsync(false);
            await ApplyDreamStateForActiveThreadAsync(false);
            UpdateAutomationLoopTimerState();
            UpdateDreamLoopTimerState();
        }

        private async Task ReloadWorkspaceChatFromDiskAsync()
        {
            _activeProject = null;
            _activeChatThread = null;

            var session = GetOrCreateSession(GetWorkspaceSessionKey(), _workingDirectory, "desktop-conversation-state.json");
            ResetLocalSessionForReload(session);
            SetCurrentSession(session);

            var loaded = await LoadSavedConversationStateAsync(session);
            if (!loaded && session.Messages.Count == 0)
            {
                AddSystemMessage("Opened workspace chat.");
            }

            SetActiveChatUseRoles(session.UseRolesEnabled);
            RefreshChatModelOptions(session);

            IsProjectThreadActive = false;
            ActiveProjectName = "Workspace Chat";
            ActiveThreadName = "Default Session";
            ActiveConversationPath = _workingDirectory;
            SetActiveThreadAutomationToggle(false);
            SetActiveThreadDreamToggle(false);
            UpdateSessionStatus(session, "Workspace Chat", session.IsProcessing);
            UpdateSessionContextUsage(session);
            UpdateAutomationLoopTimerState();
            UpdateDreamLoopTimerState();
        }

        private void ResetLocalSessionForReload(ChatSessionState session, Project? project = null)
        {
            session.IsLoaded = false;
            session.Messages.ReplaceAll([]);
            session.Context = CreateConversationContext(session.WorkingDirectory, session, project);
            session.ContextUsage = "Context: 0 tokens";
            // The context has been rebuilt from disk here, so this view model owns the figure
            // again until the process running the conversation reports its own.
            AutomatonDebug.Log($"[ContextUsage] {session.Key}: context rebuilt from disk, reverting to the local estimate");
            session.ContextUsageFromHost = false;
            session.LastLoggedContextUsage = null;
            _currentLocalStreamingMessage = null;
            _currentLocalStreamingMessageId = null;
            ResetConversationScrollState(session);
        }

        private static string GetRemoteConversationSessionKey(ConnectedDeviceInfo device, string threadId)
        {
            return $"remote:{device.DeviceId}:{threadId}";
        }

        private Core.Services.ConversationPersistenceService CreatePersistenceService(string relativeFilePath, string? workingDirectory = null)
        {
            Core.Services.ConversationPersistenceService persistenceService;

            // For workspace-level conversations (desktop-conversation-state.json), use centralized path
            // For project-level conversations, use the project's .automaton folder
            if (relativeFilePath == "desktop-conversation-state.json" && 
                (workingDirectory == null || workingDirectory == _workingDirectory))
            {
                // Workspace session - use centralized path from AutomatonPaths
                persistenceService = new Core.Services.ConversationPersistenceService();
            }
            else
            {
                // Project session - use project-specific path
                // Pass the sessionKey as stateId to uniquely identify each thread in SQLite
                // This ensures each thread's conversation is stored separately
                persistenceService = new Core.Services.ConversationPersistenceService(relativeFilePath, workingDirectory ?? _workingDirectory);
            }

            persistenceService.OnStateSaved += OnConversationStateSaved;
            return persistenceService;
        }

}
