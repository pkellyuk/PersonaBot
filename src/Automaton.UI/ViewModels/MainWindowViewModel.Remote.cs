using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    // REMOTE DEVICE AND EVENT HANDLER METHODS
    // ============================================================================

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

            foreach (var staleDeviceId in _remoteDeviceTreeSnapshotSequences.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
            {
                _remoteDeviceTreeSnapshotSequences.Remove(staleDeviceId);
            }

            RefreshActiveRemoteProjectBrowser();
        }

        private async Task RefreshRemoteConversationForEventAsync(ChatSessionState session, RemoteConversationUpdatedEnvelope envelope)
        {
            AutomatonDebug.Log($"[REMOTECHAT] RefreshRemoteConversationForEventAsync: Entry - sessionKey={session.Key}, threadId={session.RemoteThreadId}, fallbackLabel={envelope.DisplayName}, revision={envelope.Revision}");
            
            try
            {
                await LoadConversationTranscriptAsync(
                    session,
                    string.IsNullOrWhiteSpace(envelope.DisplayName) ? ActiveThreadName : envelope.DisplayName,
                    silent: true,
                    forceRefresh: true,
                    suppressLoadingDialog: true,
                    preserveVisibleMessages: true,
                    minimumRevision: envelope.Revision);
                AutomatonDebug.Log($"[REMOTECHAT] RefreshRemoteConversationForEventAsync: LoadConversationTranscriptAsync completed");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[REMOTECHAT] RefreshRemoteConversationForEventAsync: Failed - {ex.Message}");
            }
            finally
            {
                // Check if there's a pending update to process
                RemoteConversationUpdatedEnvelope? pendingUpdate = null;
                lock (_remoteDeviceThreads)
                {
                    pendingUpdate = _pendingRemoteConversationUpdate;
                    _pendingRemoteConversationUpdate = null;
                }

                Interlocked.Exchange(ref _remoteConversationRefreshInFlight, 0);

                // If there was a pending update, process it now
                if (pendingUpdate != null)
                {
                    // Re-check the session is still valid and matches the pending update
                    var currentSession = _currentChatSession;
                    if (currentSession != null &&
                        IsConversationUpdateForSession(currentSession, pendingUpdate, out _, out _))
                    {
                        AutomatonDebug.Log($"[REMOTECHAT] RefreshRemoteConversationForEventAsync: Processing pending update");
                        Interlocked.Exchange(ref _remoteConversationRefreshInFlight, 1);
                        RefreshRemoteConversationForEventAsync(currentSession, pendingUpdate).FireAndForget();
                    }
                }
                else
                {
                    AutomatonDebug.Log($"[REMOTECHAT] RefreshRemoteConversationForEventAsync: Exiting");
                }
            }
        }

        private void OnRemoteConversationUpdatedReceived(object? sender, RemoteConversationUpdatedEnvelope envelope)
        {
            AutomatonDebug.Log($"[REMOTECHAT] OnRemoteConversationUpdatedReceived: Entry - sourceDeviceId={envelope.SourceDeviceId}, stateId={envelope.StateId}, displayName={envelope.DisplayName}, revision={envelope.Revision}");
            
            var session = _currentChatSession;
            if (session == null)
            {
                AutomatonDebug.Log("[REMOTECHAT] OnRemoteConversationUpdatedReceived: Early exit - no current session");
                return;
            }

            if (!IsConversationUpdateForSession(session, envelope, out var isRemoteMatch, out var isLocalSourceMatch))
            {
                AutomatonDebug.Log($"[REMOTECHAT] OnRemoteConversationUpdatedReceived: Early exit - session check failed (sessionKey={session?.Key}, isRemote={session?.IsRemoteConversation}, deviceMatch={isRemoteMatch}, localSourceMatch={isLocalSourceMatch})");
                return;
            }

            if (!TryRecordRemoteConversationUpdateRevision(envelope))
            {
                AutomatonDebug.Log("[REMOTECHAT] OnRemoteConversationUpdatedReceived: Ignoring stale conversation update");
                return;
            }

            AutomatonDebug.Log($"[REMOTECHAT] OnRemoteConversationUpdatedReceived: Matched! Triggering refresh");
            var hasStreamingPayload = !string.IsNullOrWhiteSpace(envelope.StreamingMessageId);
            var hasStatusPayload = envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText);

            if (hasStatusPayload || envelope.Messages.Count > 0)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => ApplyRemoteConversationUpdateStatus(session, envelope),
                    Avalonia.Threading.DispatcherPriority.Background);
            }

            if (hasStreamingPayload &&
                session.IsRemoteConversation &&
                !session.IsProcessing &&
                session.GenerationCancellation == null)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => ApplyRemoteConversationStreamingUpdate(session, envelope),
                    Avalonia.Threading.DispatcherPriority.Background);
                return;
            }

            if (hasStatusPayload && envelope.Messages.Count == 0)
            {
                return;
            }

            // While this session is actively streaming, the direct QueryStreamingAsync response
            // owns the final transcript reconciliation. Running a broadcast refresh at the same
            // time makes the live stream bubble and fetched transcript fight each other.
            if (session.IsProcessing || session.GenerationCancellation != null)
            {
                AutomatonDebug.Log("[REMOTECHAT] OnRemoteConversationUpdatedReceived: Deferring refresh while session is processing");
                return;
            }

            if (Interlocked.Exchange(ref _remoteConversationRefreshInFlight, 1) != 0)
            {
                // Refresh already in flight - queue this event so it gets processed after
                // Only keep the most recent event to avoid queue buildup
                lock (_remoteDeviceThreads)
                {
                    if (_pendingRemoteConversationUpdate == null ||
                        IsRemoteConversationUpdateNewer(envelope, _pendingRemoteConversationUpdate))
                    {
                        _pendingRemoteConversationUpdate = envelope;
                    }
                }
                return;
            }

            RefreshRemoteConversationForEventAsync(session, envelope).FireAndForget();
        }

        private bool TryRecordRemoteConversationUpdateRevision(RemoteConversationUpdatedEnvelope envelope)
        {
            if (envelope.Revision <= 0)
            {
                return true;
            }

            var key = GetRemoteConversationUpdateKey(envelope.SourceDeviceId, envelope.StateId);
            lock (_remoteConversationUpdateRevisions)
            {
                if (_remoteConversationUpdateRevisions.TryGetValue(key, out var existingRevision) &&
                    envelope.Revision <= existingRevision)
                {
                    return false;
                }

                _remoteConversationUpdateRevisions[key] = envelope.Revision;
                return true;
            }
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
            var key = GetRemoteConversationUpdateKey(sourceDeviceId, stateId);
            lock (_remoteConversationUpdateRevisions)
            {
                return !_remoteConversationUpdateRevisions.TryGetValue(key, out var latestRevision) ||
                       transcript.Revision >= latestRevision;
            }
        }

        private static bool IsRemoteConversationUpdateNewer(
            RemoteConversationUpdatedEnvelope candidate,
            RemoteConversationUpdatedEnvelope current)
        {
            if (candidate.Revision > 0 || current.Revision > 0)
            {
                return candidate.Revision > current.Revision;
            }

            return DateTimeOffset.TryParse(candidate.LastSavedAt, out var candidateSavedAt) &&
                   (!DateTimeOffset.TryParse(current.LastSavedAt, out var currentSavedAt) ||
                    candidateSavedAt > currentSavedAt);
        }

        private static string GetRemoteConversationUpdateKey(string? sourceDeviceId, string? stateId)
        {
            return $"{sourceDeviceId ?? string.Empty}|{NormalizeConversationStateId(stateId)}";
        }

        private bool IsConversationUpdateForSession(
            ChatSessionState? session,
            RemoteConversationUpdatedEnvelope envelope,
            out bool isRemoteMatch,
            out bool isLocalSourceMatch)
        {
            isRemoteMatch = false;
            isLocalSourceMatch = false;

            if (session == null)
            {
                return false;
            }

            isRemoteMatch = session.IsRemoteConversation &&
                            session.RemoteDevice != null &&
                            string.Equals(session.RemoteDevice.DeviceId, envelope.SourceDeviceId, StringComparison.Ordinal) &&
                            IsSessionConversationStateMatch(session, envelope.StateId);

            isLocalSourceMatch = !session.IsRemoteConversation &&
                                 string.Equals(_localDeviceId, envelope.SourceDeviceId, StringComparison.Ordinal) &&
                                 IsSessionConversationStateMatch(session, envelope.StateId);

            return isRemoteMatch || isLocalSourceMatch;
        }

        private static bool IsSessionConversationStateMatch(ChatSessionState session, string? stateId)
        {
            if (string.IsNullOrWhiteSpace(stateId))
            {
                return false;
            }

            var candidateStateIds = new[]
            {
                session.ThreadId,
                session.RemoteThreadId,
                GetConversationStateId(session),
                session.PersistencePath
            };

            return candidateStateIds
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
                .Any(candidate => string.Equals(candidate, stateId, StringComparison.Ordinal));
        }

        private void ApplyRemoteConversationUpdateStatus(
            ChatSessionState session,
            RemoteConversationUpdatedEnvelope envelope)
        {
            if (!session.IsRemoteConversation)
            {
                return;
            }

            if (envelope.IsProcessing.HasValue)
            {
                var statusText = string.IsNullOrWhiteSpace(envelope.StatusText)
                    ? (envelope.IsProcessing.Value ? "LLM busy" : $"Chatting with {session.RemoteDevice?.DeviceName ?? envelope.DisplayName}")
                    : envelope.StatusText;
                UpdateSessionStatus(session, statusText, envelope.IsProcessing.Value);
                return;
            }

            // When IsProcessing is not explicitly set, avoid downgrading an existing
            // "busy" state based on message-role heuristics.  Mid-generation saves by
            // the remote device may carry no status payload; that shouldn't clear the
            // "LLM busy" indicator on the viewer.
            if (session.IsProcessing || session.GenerationCancellation != null)
            {
                return;
            }

            var latestRole = envelope.Messages
                .Where(message => message != null)
                .Select(message => message.Role ?? string.Empty)
                .LastOrDefault(role => !string.Equals(role, "system", StringComparison.OrdinalIgnoreCase));

            if (string.Equals(latestRole, "user", StringComparison.OrdinalIgnoreCase))
            {
                UpdateSessionStatus(session, "LLM busy", true);
                return;
            }

            if (session.IsProcessing)
            {
                var deviceName = session.RemoteDevice?.DeviceName ?? envelope.DisplayName;
                UpdateSessionStatus(session, $"Chatting with {deviceName}", false);
            }
        }

        private void ApplyRemoteConversationStreamingUpdate(
            ChatSessionState session,
            RemoteConversationUpdatedEnvelope envelope)
        {
            if (!ReferenceEquals(session, _currentChatSession) ||
                !session.IsRemoteConversation ||
                string.IsNullOrWhiteSpace(envelope.StreamingMessageId) ||
                !string.Equals(envelope.StreamingRole, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var assistantMessage = GetOrCreateLocalStreamingAssistantMessage(session, envelope.StreamingMessageId);
            if (envelope.IsStreamingFinal == true)
            {
                assistantMessage.FlushStreamingContent();
                assistantMessage.Content = envelope.StreamingContent ?? string.Empty;
                assistantMessage.IsStreaming = false;
                _currentLocalStreamingMessage = null;
                _currentLocalStreamingMessageId = null;
            }
            else if (!string.IsNullOrEmpty(envelope.StreamingDelta))
            {
                assistantMessage.AppendStreamingContent(envelope.StreamingDelta);
            }
            else if (!string.IsNullOrEmpty(envelope.StreamingContent))
            {
                assistantMessage.Content = envelope.StreamingContent;
                assistantMessage.IsStreaming = true;
            }

            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        }

}
