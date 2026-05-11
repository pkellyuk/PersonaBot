using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Views;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // REQUEST/RESPONSE STYLE EVENT HANDLERS (New Protocol)
    // ============================================================================

        private void PruneDisconnectedRemoteCaches()
        {
            if (_deviceTopologyService == null)
            {
                _remoteDeviceProjects.Clear();
                _remoteDeviceThreads.Clear();
                return;
            }

            var connectedDeviceIds = _deviceTopologyService.Devices
                .Where(device => !string.Equals(device.DeviceId, _localDeviceId, StringComparison.Ordinal))
                .Select(device => device.DeviceId)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var staleDeviceId in _remoteDeviceProjects.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
            {
                _remoteDeviceProjects.Remove(staleDeviceId);
            }

            foreach (var staleDeviceId in _remoteDeviceThreads.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
            {
                _remoteDeviceThreads.Remove(staleDeviceId);
            }

            RefreshActiveRemoteProjectBrowser();
        }

        private void ResolvePendingQuestion(QuestionResponse response)
        {
            var pending = _pendingQuestionRequest;
            _pendingQuestionRequest = null;

            foreach (var option in _questionDialogOptions)
            {
                option.PropertyChanged -= OnQuestionDialogOptionPropertyChanged;
            }

            _questionDialogOptions.Clear();
            RaiseQuestionDialogStateChanged();

            ShowQuestionDialog = false;
            QuestionDialogTitle = "Question";
            QuestionDialogMessage = string.Empty;
            QuestionDialogMultiSelect = false;
            QuestionDialogFreeTextAnswer = string.Empty;

            pending?.TrySetResult(response);
        }

        private void OnRemotePollingTimerTick(object? sender, EventArgs e)
        {
            // Poll tree from all connected remote devices
            if (_deviceTopologyService == null)
            {
                AutomatonDebug.Log("[TREEREMOTE] OnRemotePollingTimerTick: topology service is null, skipping");
                return;
            }

            var remoteDevices = _deviceTopologyService.Devices
                .Where(d => !string.Equals(d.DeviceId, _localDeviceId, StringComparison.Ordinal))
                .ToList();

            AutomatonDebug.Log($"[TREEREMOTE] OnRemotePollingTimerTick: found {remoteDevices.Count} remote devices");
            foreach (var device in remoteDevices)
            {
                var currentRevision = _remoteDeviceTreeRevisions.TryGetValue(device.DeviceId, out var rev) ? rev : 0;
                AutomatonDebug.Log($"[TREEREMOTE] Polling {device.DeviceName} ({device.DeviceId}), currentRevision={currentRevision}");
                _remoteSessionService.SendGetTreeRequest(device.DeviceId, currentRevision);
            }

            // If viewing a remote conversation, poll for updates
            var session = _currentChatSession;
            if (session?.IsRemoteConversation == true && session.RemoteDevice != null)
            {
                var stateId = GetConversationStateId(session);
                if (!string.IsNullOrWhiteSpace(stateId))
                {
                    var convKey = $"{session.RemoteDevice.DeviceId}|{stateId}";
                    var currentRevision = _remoteConversationRevisions.TryGetValue(convKey, out var rev) ? rev : 0;
                    _remoteSessionService.SendGetConversationRequest(session.RemoteDevice.DeviceId, stateId, currentRevision);
                }
            }
        }

        // Debounced menu rebuild to avoid excessive rebuilds during rapid tree updates
    private CancellationTokenSource? _menuRebuildDebounceCts;
    private const int MenuRebuildDebounceMs = 500;

    private void RebuildDevicesMenuDebounced()
    {
        _menuRebuildDebounceCts?.Cancel();
        _menuRebuildDebounceCts = new CancellationTokenSource();
        var token = _menuRebuildDebounceCts.Token;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(MenuRebuildDebounceMs, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RebuildDevicesMenu();
                    AutomatonDebug.Log("[TREEREMOTE] Menu rebuilt after debounce");
                });
            }
            catch (TaskCanceledException)
            {
                // Expected when debounce is reset
            }
        }, token);
    }

    private void OnTreeResponseReceived(object? sender, TreeResponseEnvelope envelope)
    {
        AutomatonDebug.Log($"[TREEREMOTE] OnTreeResponseReceived: ENTRY - sourceDeviceId={envelope.SourceDeviceId}, revision={envelope.Revision}, isEmpty={envelope.IsEmpty}, snapshot={envelope.Snapshot != null}");

            if (envelope.IsEmpty)
            {
                // Tree hasn't changed, nothing to do
                AutomatonDebug.Log("[TREEREMOTE] Tree unchanged, skipping update");
                return;
            }

            // Update revision tracking
            _remoteDeviceTreeRevisions[envelope.SourceDeviceId] = envelope.Revision;
            AutomatonDebug.Log($"[TREEREMOTE] Updated revision for {envelope.SourceDeviceId} to {envelope.Revision}");

            // Update cached projects and threads
            var projects = envelope.Snapshot.Projects
                .Select(p => new RemoteProjectTreeItem
                {
                    Id = p.Id,
                    Name = p.Name,
                    Path = p.Path,
                    ThreadCount = p.ThreadCount
                })
                .ToList();

            var threads = envelope.Snapshot.Threads
                .Select(t => new RemoteThreadTreeItem
                {
                    Id = t.Id,
                    Name = t.Name,
                    ProjectId = t.ProjectId,
                    ProjectName = t.ProjectName,
                    ProjectPath = t.ProjectPath,
                    AutomationEnabled = t.AutomationEnabled,
                    LastModifiedAt = t.LastModifiedAt
                })
                .ToList();

            AutomatonDebug.Log($"[TREEREMOTE] Parsed {projects.Count} projects, {threads.Count} threads from snapshot");

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _remoteDeviceProjects[envelope.SourceDeviceId] = projects;
                _remoteDeviceThreads[envelope.SourceDeviceId] = threads;
                AutomatonDebug.Log($"[TREEREMOTE] Cached {_remoteDeviceProjects.Count} device projects, {_remoteDeviceThreads.Count} device threads");
                RebuildDevicesMenuDebounced();
                AutomatonDebug.Log($"[TREEREMOTE] Applied tree update: {projects.Count} projects, {threads.Count} threads");
            }, Avalonia.Threading.DispatcherPriority.Background);
        }

        private void OnConversationResponseReceived(object? sender, ConversationResponseEnvelope envelope)
        {
            AutomatonDebug.Log($"[CONV_RESPONSE] OnConversationResponseReceived: sourceDeviceId={envelope.SourceDeviceId}, stateId={envelope.StateId}, revision={envelope.Revision}, isEmpty={envelope.IsEmpty}, messageCount={envelope.Messages?.Count ?? 0}");

            if (envelope.IsEmpty)
            {
                // Conversation hasn't changed, nothing to do
                AutomatonDebug.Log("[CONV_RESPONSE] Conversation unchanged, skipping update");
                return;
            }

            var session = _currentChatSession;
            if (session == null || !session.IsRemoteConversation)
            {
                AutomatonDebug.Log("[CONV_RESPONSE] No active remote session, skipping");
                return;
            }

            // Check if this response is for the current session's conversation
            if (!string.Equals(session.RemoteDevice?.DeviceId, envelope.SourceDeviceId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[CONV_RESPONSE] Response from different device than current session, skipping");
                return;
            }

            var stateId = GetConversationStateId(session);
            if (!string.Equals(stateId, envelope.StateId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[CONV_RESPONSE] Response for different conversation (stateId={envelope.StateId} vs current={stateId}), skipping");
                return;
            }

            // Update revision tracking
            var revisionKey = $"{envelope.SourceDeviceId}|{envelope.StateId}";
            _remoteConversationRevisions[revisionKey] = envelope.Revision;

            // Apply status update if provided
            if (envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var statusText = string.IsNullOrWhiteSpace(envelope.StatusText)
                        ? (envelope.IsProcessing.Value ? "LLM busy" : "Chatting")
                        : envelope.StatusText;
                    UpdateSessionStatus(session, statusText, envelope.IsProcessing ?? false);
                }, Avalonia.Threading.DispatcherPriority.Background);

                if (envelope.IsProcessing == false)
                {
                    _ = RefreshRemoteConversationAfterIdleAsync(session);
                }
            }

            // Apply message updates if any
            if (envelope.Messages?.Count > 0)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ApplyRemoteConversationMessages(session, envelope.Messages, envelope.DisplayName);
                }, Avalonia.Threading.DispatcherPriority.Background);
            }
        }

        private void ApplyRemoteConversationMessages(ChatSessionState session, List<Message> messages, string displayName)
        {
            // Skip incremental updates for now - initial load already populates messages
            // and streaming updates are handled via ConversationStreamingUpdated events
            // Full reloads cause the loading dialog to appear every 5 seconds
            AutomatonDebug.Log($"[UIUPDATE] Remote conversation messages received (skipped - handled via streaming): {messages.Count} messages");
        }

        private bool IsRemoteConversationTranscriptCurrent(ChatSessionState session, RemoteConversationTranscript transcript, long minimumRevision)
        {
            if (minimumRevision <= 0 || transcript.Revision <= 0)
            {
                return true;
            }

            if (transcript.Revision < minimumRevision)
            {
                return false;
            }

            var sourceDeviceId = session.RemoteDevice?.DeviceId ?? _localDeviceId ?? string.Empty;
            var stateId = string.IsNullOrWhiteSpace(transcript.StateId) ? GetConversationStateId(session) : transcript.StateId;
            var revisionKey = $"{sourceDeviceId}|{stateId}";
            return !_remoteConversationRevisions.TryGetValue(revisionKey, out var latestRevision) ||
                   transcript.Revision >= latestRevision;
        }
private void OnConversationUpdatedReceived(object? sender, RemoteConversationUpdatedEnvelope envelope)
        {
            AutomatonDebug.Log($"[CONV_UPDATED] OnConversationUpdatedReceived: sourceDeviceId={envelope.SourceDeviceId}, stateId={envelope.StateId}, streamingMessageId={envelope.StreamingMessageId}, isFinal={envelope.IsStreamingFinal}");

            // Only apply if we're viewing a remote conversation from this device
            var session = _currentChatSession;
            if (session == null || !session.IsRemoteConversation || session.RemoteDevice == null)
            {
                return;
            }

            if (!string.Equals(session.RemoteDevice.DeviceId, envelope.SourceDeviceId, StringComparison.Ordinal))
            {
                return;
            }

            var stateId = GetConversationStateId(session);
            if (!string.Equals(stateId, envelope.StateId, StringComparison.Ordinal))
            {
                return;
            }

            // Update status if provided
            if (envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var statusText = string.IsNullOrWhiteSpace(envelope.StatusText)
                        ? (envelope.IsProcessing.Value ? "LLM busy" : "Chatting")
                        : envelope.StatusText;
                    UpdateSessionStatus(session, statusText, envelope.IsProcessing ?? false);
                }, Avalonia.Threading.DispatcherPriority.Background);
            }

            // Apply streaming updates if provided
            if (!string.IsNullOrWhiteSpace(envelope.StreamingMessageId))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    AutomatonDebug.Log($"[UIUPDATE] Remote streaming update: messageId={envelope.StreamingMessageId}, delta={(string.IsNullOrEmpty(envelope.StreamingDelta) ? "(null)" : $"'{envelope.StreamingDelta.Substring(0, Math.Min(50, envelope.StreamingDelta.Length))}...'")}, isFinal={envelope.IsStreamingFinal}");
                    ApplyRemoteStreamingUpdate(session, envelope.StreamingMessageId, envelope.StreamingRole, envelope.StreamingDelta, envelope.StreamingContent, envelope.IsStreamingFinal.GetValueOrDefault(), envelope.Messages);
                }, Avalonia.Threading.DispatcherPriority.Background);
            }
        }

        private void ApplyRemoteStreamingUpdate(ChatSessionState session, string messageId, string? role, string? delta, string? content, bool? isFinal, List<Message>? messages)
        {
            AutomatonDebug.Log($"[UIUPDATE] ApplyRemoteStreamingUpdate: messageId={messageId}, content={content?.Length ?? 0} chars, delta={delta?.Length ?? 0} chars, isFinal={isFinal}, messageCount={messages?.Count ?? 0}");

            // Append to raw chat debug window if open
            RawChatWindow.Instance?.AppendRemoteContent($"messageId={messageId}, isFinal={isFinal}, content=\"{content}\", delta=\"{delta}\"");

            // Apply streaming delta to the current remote session
            if (_remoteStreamingMessage != null &&
                (!string.Equals(_remoteStreamingMessageId, messageId, StringComparison.Ordinal) ||
                 !ReferenceEquals(session.Messages.LastOrDefault(), _remoteStreamingMessage)))
            {
                _remoteStreamingMessage.IsStreaming = false;
                _remoteStreamingMessage = null;
                _remoteStreamingMessageId = null;
            }

            if (_remoteStreamingMessage == null &&
                !string.IsNullOrWhiteSpace(content) &&
                session.Messages.LastOrDefault() is { Kind: ChatMessage.ChatMessageKind.Assistant } lastAssistantMessage &&
                string.Equals(NormalizeMessageContent(lastAssistantMessage.Content), NormalizeMessageContent(content), StringComparison.Ordinal))
            {
                lastAssistantMessage.IsStreaming = isFinal != true;
                if (isFinal == true)
                {
                    _remoteStreamingMessageId = null;
                }

                return;
            }

            var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref _remoteStreamingMessage);
            _remoteStreamingMessage ??= assistantMessage;
            _remoteStreamingMessageId ??= messageId;

            // Find the matching message in the envelope to get message parts (reasoning, tool calls, etc.)
            // Only use AppendAssistantMessageContent if content does NOT already contain complete  blocks
            // (if  is present, content is already complete and should be set directly)
            var contentHasThinkBlocks = content?.Contains("", StringComparison.Ordinal) == true;
            var envelopeMessage = !contentHasThinkBlocks
                ? messages?.FirstOrDefault(m =>
                    string.Equals(m.Id, messageId, StringComparison.Ordinal) ||
                    (m.Role == "assistant" && string.Equals(NormalizeMessageContent(m.Content), NormalizeMessageContent(content ?? string.Empty), StringComparison.Ordinal)))
                : null;

            if (envelopeMessage != null && !contentHasThinkBlocks)
            {
                // Use the unified method to handle reasoning parts, content, and tool parts
                AppendAssistantMessageContent(assistantMessage, envelopeMessage);
            }
            else if (!string.IsNullOrWhiteSpace(content))
            {
                assistantMessage.FlushStreamingContent();
                if (!string.Equals(assistantMessage.Content, content, StringComparison.Ordinal))
                {
                    assistantMessage.Content = content;
                }
            }
            else if (!string.IsNullOrEmpty(delta))
            {
                assistantMessage.AppendStreamingContent(delta);
            }

            if (isFinal == true)
            {
                // Finalize the streaming message
                if (_remoteStreamingMessage != null)
                {
                    AutomatonDebug.Log($"[UIUPDATE] Finalizing remote streaming message");
                    _remoteStreamingMessage.IsStreaming = false;
                }
                _remoteStreamingMessage = null;
                _remoteStreamingMessageId = null;
            }

            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        }

        private async Task RefreshRemoteConversationAfterIdleAsync(ChatSessionState session)
        {
            try
            {
                await LoadConversationTranscriptAsync(
                    session,
                    GetConversationDisplayName(session),
                    silent: true,
                    forceRefresh: true,
                    suppressLoadingDialog: true,
                    preserveVisibleMessages: true);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[CONV_UPDATED] Idle transcript refresh failed: {ex.Message}");
            }
        }

        // Field to track remote streaming message (separate from local streaming)
        private ChatMessage? _remoteStreamingMessage;
        private string? _remoteStreamingMessageId;

}
