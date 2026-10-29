using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
    // REMOTE DEVICE TREE POLLING (Request/Response Protocol)
    // ============================================================================

    /// <summary>
    /// Drops cached tree state for devices that are no longer connected.
    /// </summary>
    /// <remarks>
    /// Runs on the UI thread while tree responses are still arriving on the
    /// protocol thread, which is why those caches are concurrent: enumerating a
    /// plain Dictionary here while a response wrote to it threw "collection was
    /// modified" straight onto the dispatcher and took the whole app down.
    /// </remarks>
    private void PruneDisconnectedRemoteCaches()
    {
        if (_deviceTopologyService == null)
        {
            _remoteDeviceProjects.Clear();
            _remoteDeviceThreads.Clear();
            _remoteDeviceTreeRevisions.Clear();
            _remoteDeviceTreeSessions.Clear();
            _remoteDeviceTreeFingerprints.Clear();
            return;
        }

        var connectedDeviceIds = _deviceTopologyService.Devices
            .Where(device => !string.Equals(device.DeviceId, _localDeviceId, StringComparison.Ordinal))
            .Select(device => device.DeviceId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var staleDeviceId in _remoteDeviceProjects.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
        {
            _remoteDeviceProjects.TryRemove(staleDeviceId, out _);
        }

        foreach (var staleDeviceId in _remoteDeviceThreads.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
        {
            _remoteDeviceThreads.TryRemove(staleDeviceId, out _);
        }

        foreach (var staleDeviceId in _remoteDeviceTreeRevisions.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
        {
            _remoteDeviceTreeRevisions.TryRemove(staleDeviceId, out _);
        }

        foreach (var staleDeviceId in _remoteDeviceTreeSessions.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
        {
            _remoteDeviceTreeSessions.TryRemove(staleDeviceId, out _);
        }

        foreach (var staleDeviceId in _remoteDeviceTreeFingerprints.Keys.Where(id => !connectedDeviceIds.Contains(id)).ToList())
        {
            _remoteDeviceTreeFingerprints.TryRemove(staleDeviceId, out _);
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

    private int _remotePollingTickCount;

    private void OnRemotePollingTimerTick(object? sender, EventArgs e)
    {
        var tickIndex = Interlocked.Increment(ref _remotePollingTickCount);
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
        if (tickIndex <= 5)
        {
            AutomatonDebug.Log($"[REMOTE_BUSY_START] OnRemotePollingTimerTick tick={tickIndex}: remoteDevices.Count={remoteDevices.Count} localDeviceId={_localDeviceId} busyCacheCount={_remoteConversationBusyState.Count} busyCacheKeys=[{string.Join(", ", _remoteConversationBusyState.Keys)}]");
        }
        foreach (var device in remoteDevices)
        {
            var currentRevision = _remoteDeviceTreeRevisions.TryGetValue(device.DeviceId, out var rev) ? rev : 0;
            AutomatonDebug.Log($"[TREEREMOTE] Polling {device.DeviceName} ({device.DeviceId}), currentRevision={currentRevision}");
            if (tickIndex <= 5)
            {
                AutomatonDebug.Log($"[REMOTE_BUSY_START] OnRemotePollingTimerTick tick={tickIndex}: polling remote device='{device.DeviceName}' deviceId={device.DeviceId} treeRevision={currentRevision}");
            }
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
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("[TREEREMOTE] OnTreeResponseReceived: null envelope, ignoring");
            return;
        }

        AutomatonDebug.Log($"[TREEREMOTE] OnTreeResponseReceived: ENTRY - sourceDeviceId={envelope.SourceDeviceId}, revision={envelope.Revision}, isEmpty={envelope.IsEmpty}, snapshot={envelope.Snapshot != null}, sessionId={envelope.SessionId}");

        // Detect remote process restart via session id. If the remote's session id
        // is new (or unknown to us), our tracked revision is stale - drop it so the
        // next poll requests a full snapshot from revision 0. Legacy peers that do
        // not send a sessionId are ignored here (no invalidation).
        var sessionChanged = false;
        if (!string.IsNullOrEmpty(envelope.SessionId))
        {
            _remoteDeviceTreeSessions.TryGetValue(envelope.SourceDeviceId, out var knownSession);
            if (!string.Equals(knownSession, envelope.SessionId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[TREEREMOTE] Session changed for {envelope.SourceDeviceId} ('{knownSession ?? "<none>"}' -> '{envelope.SessionId}'); resetting tracked revision to force re-fetch");
                _remoteDeviceTreeRevisions[envelope.SourceDeviceId] = 0;
                _remoteDeviceTreeSessions[envelope.SourceDeviceId] = envelope.SessionId;
                sessionChanged = true;
                // If this response is empty there is nothing to apply yet; the next
                // polling tick will send ifRevisionGreaterThan=0 and pull the snapshot.
                // If non-empty we fall through and apply it normally.
            }
        }

        if (envelope.IsEmpty)
        {
            if (sessionChanged)
            {
                AutomatonDebug.Log($"[TREEREMOTE] Empty tree response carried a new session for {envelope.SourceDeviceId}; requesting full tree");
                _remoteSessionService.SendGetTreeRequest(envelope.SourceDeviceId, 0);
            }
            else if (!_remoteDeviceProjects.ContainsKey(envelope.SourceDeviceId) &&
                     !_remoteDeviceThreads.ContainsKey(envelope.SourceDeviceId) &&
                     _remoteDeviceTreeRevisions.TryGetValue(envelope.SourceDeviceId, out var trackedRevision) &&
                     trackedRevision > 0)
            {
                AutomatonDebug.Log($"[TREEREMOTE] Empty tree response for {envelope.SourceDeviceId} but no cached tree exists; resetting revision and requesting full tree");
                _remoteDeviceTreeRevisions[envelope.SourceDeviceId] = 0;
                _remoteSessionService.SendGetTreeRequest(envelope.SourceDeviceId, 0);
            }

            // Tree hasn't changed, nothing to do
            AutomatonDebug.Log("[TREEREMOTE] Tree unchanged, skipping update");
            return;
        }

        ApplyRemoteTreeSnapshot(envelope.SourceDeviceId, envelope.Revision, envelope.Snapshot, updateTrackedRevision: true);
    }

    private void OnTreeSnapshotReceived(object? sender, RemoteTreeSnapshotEnvelope envelope)
    {
        AutomatonDebug.Log($"[TREEREMOTE] OnTreeSnapshotReceived: sourceDeviceId={envelope.SourceDeviceId}, sequence={envelope.Sequence}, projects={envelope.Snapshot?.Projects?.Count ?? 0}, threads={envelope.Snapshot?.Threads?.Count ?? 0}");
        ApplyRemoteTreeSnapshot(envelope.SourceDeviceId, envelope.Sequence, envelope.Snapshot, updateTrackedRevision: false);
    }

    private void ApplyRemoteTreeSnapshot(
        string sourceDeviceId,
        long revision,
        RemoteTreeSnapshot? snapshot,
        bool updateTrackedRevision)
    {
        if (snapshot == null)
        {
            AutomatonDebug.LogWarning($"[TREEREMOTE] Ignoring null tree snapshot from {sourceDeviceId}");
            return;
        }

        // Update cached projects and threads
        var projects = snapshot.Projects
            .Select(p => new RemoteProjectTreeItem
            {
                Id = p.Id,
                Name = p.Name,
                Path = p.Path,
                ThreadCount = p.ThreadCount
            })
            .ToList();

        var threads = snapshot.Threads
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
        AutomatonDebug.Log($"[REMOTE_BUSY_TREE] ApplyRemoteTreeSnapshot: sourceDeviceId={sourceDeviceId} revision={revision} projects={projects.Count} threads={threads.Count}");
        foreach (var p in projects)
        {
            AutomatonDebug.Log($"[REMOTE_BUSY_TREE] ApplyRemoteTreeSnapshot:   project id={p.Id} name='{p.Name}' path='{p.Path}' threadCount={p.ThreadCount}");
        }
        foreach (var t in threads)
        {
            AutomatonDebug.Log($"[REMOTE_BUSY_TREE] ApplyRemoteTreeSnapshot:   thread id={t.Id} name='{t.Name}' projectId={t.ProjectId} projectName='{t.ProjectName}' automation={t.AutomationEnabled} lastModified={t.LastModifiedAt}");
        }

        var projectsAdvertiseThreads = projects.Any(project => project.ThreadCount > 0);
        if (projectsAdvertiseThreads && threads.Count == 0 &&
            _remoteDeviceThreads.TryGetValue(sourceDeviceId, out var existingThreads) &&
            existingThreads.Count > 0)
        {
            AutomatonDebug.LogWarning($"[TREEREMOTE] Ignoring incomplete tree snapshot from {sourceDeviceId}: projects advertise threads but thread list is empty");
            return;
        }

        // Update request/response revision tracking only after the snapshot passes
        // consistency checks. Broadcast tree_snapshot messages use their own
        // sequence numbers, so they must not be sent back as get_tree revisions.
        if (updateTrackedRevision)
        {
            _remoteDeviceTreeRevisions[sourceDeviceId] = revision;
            AutomatonDebug.Log($"[TREEREMOTE] Updated revision for {sourceDeviceId} to {revision}");
        }
        else
        {
            AutomatonDebug.Log($"[TREEREMOTE] Applied broadcast tree snapshot sequence {revision} without updating request revision for {sourceDeviceId}");
        }

        // Compute a fingerprint of the snapshot so we can skip rebuilding when
        // nothing has actually changed (safety net for the server-side IsEmpty).
        var snapshotFingerprint = ComputeTreeSnapshotFingerprint(projects, threads);

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Skip if the incoming data is identical to what we already have cached.
            if (_remoteDeviceTreeFingerprints.TryGetValue(sourceDeviceId, out var previous)
                && string.Equals(previous, snapshotFingerprint, StringComparison.Ordinal))
            {
                AutomatonDebug.Log("[TREEREMOTE] Snapshot fingerprint unchanged, skipping menu rebuild");
                return;
            }

            _remoteDeviceTreeFingerprints[sourceDeviceId] = snapshotFingerprint;
            _remoteDeviceProjects[sourceDeviceId] = projects;
            _remoteDeviceThreads[sourceDeviceId] = threads;
            AutomatonDebug.Log($"[TREEREMOTE] Cached {_remoteDeviceProjects.Count} device projects, {_remoteDeviceThreads.Count} device threads");
            RebuildDevicesMenuDebounced();
            AutomatonDebug.Log($"[TREEREMOTE] Applied tree update: {projects.Count} projects, {threads.Count} threads");
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private static string ComputeTreeSnapshotFingerprint(
        List<RemoteProjectTreeItem> projects,
        List<RemoteThreadTreeItem> threads)
    {
        // Build a deterministic, compact fingerprint from project/thread identity
        // and key mutable fields so we can detect when nothing has changed.
        var sb = new StringBuilder();
        foreach (var p in projects.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            sb.Append("P:").Append(p.Id).Append('|').Append(p.ThreadCount).Append(';');
        }

        foreach (var t in threads.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            sb.Append("T:").Append(t.Id)
              .Append('|').Append(t.Name)
              .Append('|').Append(t.ProjectId)
              .Append('|').Append(t.AutomationEnabled)
              .Append('|').Append(t.LastModifiedAt)
              .Append(';');
        }

        return sb.ToString();
    }

    private void OnConversationResponseReceived(object? sender, ConversationResponseEnvelope envelope)
    {
        AutomatonDebug.Log($"[CONV_RESPONSE] OnConversationResponseReceived: sourceDeviceId={envelope.SourceDeviceId}, stateId={envelope.StateId}, revision={envelope.Revision}, isEmpty={envelope.IsEmpty}, messageCount={envelope.Messages?.Count ?? 0}");
        AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived: ENTRY source=response sourceDeviceId={envelope.SourceDeviceId} stateId='{envelope.StateId}' revision={envelope.Revision} isEmpty={envelope.IsEmpty} isProcessing={(envelope.IsProcessing.HasValue ? envelope.IsProcessing.Value.ToString() : "<null>")} statusText='{envelope.StatusText}' messageCount={envelope.Messages?.Count ?? 0}");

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

        var revisionKey = $"{envelope.SourceDeviceId}|{envelope.StateId}";
        var existingRevision = _remoteConversationRevisions.TryGetValue(revisionKey, out var existing) ? existing : 0;
        var revisionAdvanced = envelope.Revision > existingRevision;
        var wasProcessing = session.IsProcessing;
        if (envelope.Revision > existingRevision)
        {
            AutomatonDebug.Log($"[CONV_RESPONSE] Advancing revision for key='{revisionKey}': {existingRevision} -> {envelope.Revision}");
            _remoteConversationRevisions[revisionKey] = envelope.Revision;
        }
        else if (envelope.Revision == existingRevision)
        {
            AutomatonDebug.Log($"[CONV_RESPONSE] Revision unchanged for key='{revisionKey}': {existingRevision}");
        }
        else
        {
            AutomatonDebug.LogWarning($"[CONV_RESPONSE] Ignoring stale/empty revision for key='{revisionKey}': incoming={envelope.Revision} existing={existingRevision} isEmpty={envelope.IsEmpty}");
        }

        // Apply status update if provided
        if (envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText))
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived: status-bearing response detected, scheduling apply on UI thread");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // Cache the live busy signal before applying so transcript loads
                // can later prefer it over the persisted (possibly stale) value.
                if (envelope.IsProcessing.HasValue)
                {
                    UpdateRemoteBusyCache(envelope.SourceDeviceId, envelope.StateId, envelope.IsProcessing.Value, envelope.StatusText);
                }

                var isProcessing = envelope.IsProcessing ?? session.IsProcessing;
                var statusText = string.IsNullOrWhiteSpace(envelope.StatusText)
                    ? (isProcessing ? "LLM busy" : "Chatting")
                    : envelope.StatusText;
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived(apply): envelope.IsProcessing={(envelope.IsProcessing.HasValue ? envelope.IsProcessing.Value.ToString() : "<null>")} sessionPrevIsProcessing={session.IsProcessing} resolvedIsProcessing={isProcessing} resolvedStatus='{statusText}' sessionKey={session.Key}");
                UpdateSessionStatus(session, statusText, isProcessing);
            }, Avalonia.Threading.DispatcherPriority.Background);

            // Only when there is something to fetch: a turn has just ended, or the host saved a
            // newer revision. The 5-second poll answers "not busy" every time, and refreshing on
            // each one reloaded the whole slice - 2 MB at a time for one chat on 29 Oct 2026 -
            // for a conversation that had not changed.
            if (envelope.IsProcessing == false && (revisionAdvanced || wasProcessing))
            {
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived: explicit IsProcessing=false, triggering RefreshRemoteConversationAfterIdleAsync sessionKey={session.Key} (revisionAdvanced={revisionAdvanced}, wasProcessing={wasProcessing})");
                _ = RefreshRemoteConversationAfterIdleAsync(session);
            }
            else if (envelope.IsProcessing == false)
            {
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived: idle and revision {envelope.Revision} unchanged; no refresh sessionKey={session.Key}");
            }
        }
        else
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationResponseReceived: NON-status response (no IsProcessing, no StatusText) - not touching busy state");
        }

        if (!string.IsNullOrWhiteSpace(envelope.ContextUsage))
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.ContextUsage = envelope.ContextUsage;
                session.ContextUsageFromHost = true;
                if (ReferenceEquals(session, _currentChatSession))
                {
                    ContextUsage = envelope.ContextUsage;
                }
            }, Avalonia.Threading.DispatcherPriority.Background);
        }

        if (envelope.IsEmpty)
        {
            // Conversation hasn't changed, but status may still have been returned.
            AutomatonDebug.Log("[CONV_RESPONSE] Conversation unchanged, skipping message update");
            return;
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
        var isStreamingChunk = !string.IsNullOrWhiteSpace(envelope.StreamingMessageId);
        var isExplicitStatus = envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText);

        // Quiet path for streaming chunks (high frequency during generation): only one
        // compact log line, no per-chunk noise. Status-bearing events stay verbose.
        if (isStreamingChunk && !isExplicitStatus)
        {
            AutomatonDebug.Log($"[CONV_UPDATED] streaming chunk source={envelope.SourceDeviceId} stateId={envelope.StateId} streamingMessageId={envelope.StreamingMessageId} isFinal={envelope.IsStreamingFinal}");
        }
        else
        {
            AutomatonDebug.Log($"[CONV_UPDATED] OnConversationUpdatedReceived: sourceDeviceId={envelope.SourceDeviceId}, stateId={envelope.StateId}, streamingMessageId={envelope.StreamingMessageId}, isFinal={envelope.IsStreamingFinal}, isProcessing={envelope.IsProcessing}, status={envelope.StatusText}");
            AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived: ENTRY source=updated sourceDeviceId={envelope.SourceDeviceId} stateId='{envelope.StateId}' isProcessing={(envelope.IsProcessing.HasValue ? envelope.IsProcessing.Value.ToString() : "<null>")} statusText='{envelope.StatusText}' streamingMessageId={envelope.StreamingMessageId} isFinal={envelope.IsStreamingFinal} displayName='{envelope.DisplayName}' lastSavedAt={envelope.LastSavedAt}");
        }

        if (!string.IsNullOrWhiteSpace(_localDeviceId) &&
            string.Equals(envelope.SourceDeviceId, _localDeviceId, StringComparison.Ordinal))
        {
            // Local-echo - ignore silently (this is a non-issue, no need to log every time).
            return;
        }

        // Streaming chunks (with a streamingMessageId, not finalised) are implicit busy
        // signals: if we're receiving deltas for a conversation, that conversation is
        // currently generating. This is what catches a peer that reconnected mid-generation
        // and missed the one-shot True/LLM busy transition broadcast.
        if (isStreamingChunk && envelope.IsStreamingFinal != true && !isExplicitStatus)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var cached = TryGetRemoteBusyCache(envelope.SourceDeviceId, envelope.StateId);
                if (cached?.IsProcessing == true)
                {
                    return; // already known busy, no-op
                }
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived: implicit busy from streaming chunk sourceDeviceId={envelope.SourceDeviceId} stateId='{envelope.StateId}' (caching True/LLM busy because chunk received without prior True transition)");
                UpdateRemoteBusyCache(envelope.SourceDeviceId, envelope.StateId, true, "LLM busy");

                var session = FindRemoteConversationSession(envelope.SourceDeviceId, envelope.StateId);
                if (session != null)
                {
                    UpdateSessionStatus(session, "LLM busy", true);
                }
                else
                {
                    var menuItem = FindRemoteConversationMenuItem(envelope.SourceDeviceId, envelope.StateId);
                    menuItem?.SetIsProcessing(true);
                }
            }, DispatcherPriority.Background);
        }

        // Route remote streaming through the same UI update logic as local streaming.
        // Convert the remote envelope to a ConversationStreamingEventInfo and call
        // ApplyStreamingConversationUpdateToCurrentLocalSession directly (NOT via
        // SystemEvents.RaiseConversationStreamingUpdated, which would create a loop:
        // RemoteSessionService.OnConversationStreamingUpdated would pick it up and
        // re-broadcast to the remote device, causing infinite ping-pong).
        if (!string.IsNullOrWhiteSpace(envelope.StreamingMessageId))
        {
            var info = new ConversationStreamingEventInfo(
                envelope.StateId,
                envelope.StreamingMessageId,
                envelope.StreamingRole ?? "assistant",
                envelope.StreamingContent ?? string.Empty,
                envelope.StreamingDelta ?? string.Empty,
                envelope.IsStreamingFinal ?? false,
                envelope.UserMessage);

            Dispatcher.UIThread.Post(() => ApplyStreamingConversationUpdateToCurrentLocalSession(info));
        }

        if (envelope.StreamEvent != null)
        {
            // Post at the same (default/Normal) priority as the text-delta path above.
            // Stream events and text deltas are interleaved content on the same wire
            // channel; posting tool events at the lower Background priority lets the
            // dispatcher drain queued text deltas ahead of them under load, which
            // reorders tool calls relative to the surrounding assistant text.
            Dispatcher.UIThread.Post(() =>
            {
                var session = _currentChatSession;
                if (session == null ||
                    !session.IsRemoteConversation ||
                    !string.Equals(session.RemoteDevice?.DeviceId, envelope.SourceDeviceId, StringComparison.Ordinal) ||
                    !string.Equals(GetConversationStateId(session), envelope.StateId, StringComparison.Ordinal))
                {
                    return;
                }

                ApplyObservedConversationStreamEvent(session, envelope.StreamEvent);
            });
        }

        if (envelope.IsProcessing.HasValue || !string.IsNullOrWhiteSpace(envelope.StatusText))
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived: status-bearing update detected, scheduling apply on UI thread");
            Dispatcher.UIThread.Post(() =>
            {
                // Write the authoritative live busy state to the cache BEFORE any session/menu
                // updates. Only do so when IsProcessing is explicit (HasValue) - null means
                // "no status change" (e.g. streaming chunks) and must not touch the cache.
                if (envelope.IsProcessing.HasValue)
                {
                    UpdateRemoteBusyCache(envelope.SourceDeviceId, envelope.StateId, envelope.IsProcessing.Value, envelope.StatusText);
                }

                var session = FindRemoteConversationSession(envelope.SourceDeviceId, envelope.StateId);
                var isProcessing = envelope.IsProcessing ?? session?.IsProcessing ?? false;
                var statusText = string.IsNullOrWhiteSpace(envelope.StatusText)
                    ? (isProcessing ? "LLM busy" : "Chatting")
                    : envelope.StatusText;
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived(apply): envelope.IsProcessing={(envelope.IsProcessing.HasValue ? envelope.IsProcessing.Value.ToString() : "<null>")} sessionFound={session != null} sessionPrevIsProcessing={session?.IsProcessing} resolvedIsProcessing={isProcessing} resolvedStatus='{statusText}' (NOTE: null IsProcessing falls back to session/false)");

                if (session != null)
                {
                    AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived(apply): routing via UpdateSessionStatus sessionKey={session.Key}");
                    UpdateSessionStatus(session, statusText, isProcessing);
                }
                else
                {
                    var menuItem = FindRemoteConversationMenuItem(envelope.SourceDeviceId, envelope.StateId);
                    AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived(apply): no session, routing via menuItem direct. FindRemoteConversationMenuItem -> {(menuItem == null ? "NULL" : $"label='{menuItem.Label}' viewType={menuItem.ViewType} remoteThreadId={menuItem.RemoteThreadId}")}");
                    menuItem?.SetIsProcessing(isProcessing);

                    if (ReferenceEquals(menuItem, SelectedMenuItem))
                    {
                        AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived(apply): updating top-level StatusText/IsProcessing (menuItem is selected) -> StatusText='{statusText}' IsProcessing={isProcessing}");
                        StatusText = statusText;
                        IsProcessing = isProcessing;
                    }
                }

                if (!isProcessing && session != null)
                {
                    AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived(apply): triggering RefreshRemoteConversationAfterIdleAsync sessionKey={session.Key}");
                    _ = RefreshRemoteConversationAfterIdleAsync(session);
                }
            }, DispatcherPriority.Background);
        }
        else
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationUpdatedReceived: NON-status update (no IsProcessing, no StatusText) - not touching busy state");
        }

        if (!string.IsNullOrWhiteSpace(envelope.ContextUsage))
        {
            var session = _currentChatSession;
            // A remote conversation must match the device it lives on. A local one is served by
            // this device's own conversation service or a headless host of ours, so the state id
            // is what identifies it - requiring a RemoteDevice match here is what kept every
            // local chat on the stale local estimate.
            var deviceMatches = session != null && (!session.IsRemoteConversation ||
                string.Equals(session.RemoteDevice?.DeviceId, envelope.SourceDeviceId, StringComparison.Ordinal));
            var stateMatches = session != null &&
                string.Equals(GetConversationStateId(session), envelope.StateId, StringComparison.Ordinal);
            if (session != null && deviceMatches && stateMatches)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    session.ContextUsage = envelope.ContextUsage;
                    session.ContextUsageFromHost = true;
                    AutomatonDebug.Log($"[ContextUsage] {session.Key}: accepted from conversation_updated envelope, {envelope.ContextUsage!.Replace(Environment.NewLine, " | ")}");
                    if (ReferenceEquals(session, _currentChatSession))
                    {
                        ContextUsage = envelope.ContextUsage;
                    }
                });
            }
            else
            {
                // The silent version of this branch is what let a wrong figure sit on screen
                // for a whole session: the envelope carried the right number, the guard threw
                // it away, and nothing said so. Name what failed to match.
                AutomatonDebug.LogWarning($"[ContextUsage] discarded envelope usage '{envelope.ContextUsage!.Replace(Environment.NewLine, " | ")}': session={(session == null ? "<none current>" : session.Key)}, deviceMatches={deviceMatches}, stateMatches={stateMatches}, envelopeStateId={envelope.StateId}, sessionStateId={(session == null ? "<none>" : GetConversationStateId(session))}, envelopeSourceDeviceId={envelope.SourceDeviceId}, sessionRemoteDeviceId={session?.RemoteDevice?.DeviceId ?? "<local>"}");
            }
        }
    }

    private static string BuildRemoteBusyKey(string deviceId, string stateId) => $"{deviceId}|{stateId}";

    private void UpdateRemoteBusyCache(string sourceDeviceId, string stateId, bool isProcessing, string? statusText)
    {
        if (string.IsNullOrWhiteSpace(sourceDeviceId) || string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning($"[REMOTE_BUSY_CACHE] UpdateRemoteBusyCache: empty key, ignoring sourceDeviceId='{sourceDeviceId}' stateId='{stateId}' isProcessing={isProcessing}");
            return;
        }

        var key = BuildRemoteBusyKey(sourceDeviceId, stateId);
        _remoteConversationBusyState.TryGetValue(key, out var previous);
        var state = new RemoteConversationBusyState(isProcessing, statusText, DateTimeOffset.UtcNow);
        _remoteConversationBusyState[key] = state;
        AutomatonDebug.Log($"[REMOTE_BUSY_CACHE] UpdateRemoteBusyCache: key={key} prev={(previous == null ? "<none>" : $"isProcessing={previous.IsProcessing} statusText='{previous.StatusText}'")} -> new=isProcessing={isProcessing} statusText='{statusText}' updatedAt={state.LastUpdatedAt:O}");
    }

    /// <summary>
    /// After a remote transcript load finishes, call this instead of UpdateSessionStatus
    /// directly so the cached live busy state wins over any stale "done loading" defaults.
    /// If no cache entry exists, falls back to what the transcript just reported.
    /// </summary>
    private void UpdateRemoteSessionStatusFromCache(ChatSessionState session, string defaultIdleStatusText)
    {
        if (session == null)
        {
            AutomatonDebug.LogWarning("[REMOTE_BUSY] UpdateRemoteSessionStatusFromCache: null session, ignoring");
            return;
        }

        var remoteDeviceId = session.RemoteDevice?.DeviceId;
        var stateId = !string.IsNullOrWhiteSpace(remoteDeviceId) ? GetConversationStateId(session) : null;
        var liveBusy = !string.IsNullOrWhiteSpace(remoteDeviceId) && !string.IsNullOrWhiteSpace(stateId)
            ? TryGetRemoteBusyCache(remoteDeviceId!, stateId!)
            : null;

        bool isProcessing;
        string statusText;
        if (liveBusy != null)
        {
            isProcessing = liveBusy.IsProcessing;
            statusText = !string.IsNullOrWhiteSpace(liveBusy.StatusText)
                ? liveBusy.StatusText!
                : (liveBusy.IsProcessing ? "LLM busy" : defaultIdleStatusText);
            AutomatonDebug.Log($"[REMOTE_BUSY] UpdateRemoteSessionStatusFromCache: sessionKey={session.Key} cache HIT -> isProcessing={isProcessing} statusText='{statusText}'");
        }
        else
        {
            // No cached status. A chat hosted on this machine never has one - the cache is
            // keyed by remote device - so "nothing cached" used to mean "idle" for every
            // local chat, and leaving a chat mid-turn and coming back switched its busy
            // indicator off while the turn carried on. The transcript that has just been
            // applied carries the host's live answer; that is what the session holds now.
            isProcessing = session.IsProcessing;
            statusText = isProcessing
                ? (string.IsNullOrWhiteSpace(session.StatusText) || session.StatusText.StartsWith("Loading", StringComparison.OrdinalIgnoreCase)
                    ? "LLM busy"
                    : session.StatusText)
                : defaultIdleStatusText;
            AutomatonDebug.Log($"[REMOTE_BUSY] UpdateRemoteSessionStatusFromCache: sessionKey={session.Key} cache MISS -> using the transcript's isProcessing={isProcessing} statusText='{statusText}'");
        }

        UpdateSessionStatus(session, statusText, isProcessing);
    }

    private RemoteConversationBusyState? TryGetRemoteBusyCache(string sourceDeviceId, string stateId)
    {
        if (string.IsNullOrWhiteSpace(sourceDeviceId) || string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        var key = BuildRemoteBusyKey(sourceDeviceId, stateId);
        _remoteConversationBusyState.TryGetValue(key, out var state);
        AutomatonDebug.Log($"[REMOTE_BUSY_CACHE] TryGetRemoteBusyCache: key={key} -> {(state == null ? "MISS" : $"HIT isProcessing={state.IsProcessing} statusText='{state.StatusText}' updatedAt={state.LastUpdatedAt:O}")}");

        // Safety net: if a busy entry hasn't been refreshed by a streaming chunk or
        // status envelope in 20s, the host almost certainly dropped its terminal
        // IsProcessing=false (crash, network blip). Force-clear so the Stop/LLM-busy
        // UI doesn't stay stuck forever.
        if (state is { IsProcessing: true } &&
            DateTimeOffset.UtcNow - state.LastUpdatedAt > TimeSpan.FromSeconds(20))
        {
            var age = DateTimeOffset.UtcNow - state.LastUpdatedAt;
            AutomatonDebug.LogWarning($"[REMOTE_BUSY_CACHE] TryGetRemoteBusyCache: stale busy entry for key={key} (age={age}); treating as idle");
            var idle = new RemoteConversationBusyState(false, "Chatting", DateTimeOffset.UtcNow);
            _remoteConversationBusyState[key] = idle;
            return idle;
        }

        return state;
    }

    private ChatSessionState? FindRemoteConversationSession(string sourceDeviceId, string stateId)
    {
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationSession: ENTRY sourceDeviceId='{sourceDeviceId}' stateId='{stateId}' totalSessions={_chatSessions.Count}");
        if (string.IsNullOrWhiteSpace(sourceDeviceId) || string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning($"[REMOTE_BUSY_KEY] FindRemoteConversationSession: EXIT (empty key) sourceDeviceId='{sourceDeviceId}' stateId='{stateId}'");
            return null;
        }

        var remoteSessions = _chatSessions.Values.Where(s => s.IsRemoteConversation).ToList();
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationSession: scanning {remoteSessions.Count} remote sessions");
        foreach (var s in remoteSessions)
        {
            var sStateId = GetConversationStateId(s);
            var deviceMatch = s.RemoteDevice != null && string.Equals(s.RemoteDevice.DeviceId, sourceDeviceId, StringComparison.Ordinal);
            var stateMatch = string.Equals(sStateId, stateId, StringComparison.Ordinal);
            AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationSession: candidate sessionKey={s.Key} remoteDeviceId='{s.RemoteDevice?.DeviceId}' remoteThreadId='{s.RemoteThreadId}' threadId='{s.ThreadId}' resolvedStateId='{sStateId}' deviceMatch={deviceMatch} stateMatch={stateMatch}");
        }

        var match = remoteSessions.FirstOrDefault(session =>
            session.RemoteDevice != null &&
            string.Equals(session.RemoteDevice.DeviceId, sourceDeviceId, StringComparison.Ordinal) &&
            string.Equals(GetConversationStateId(session), stateId, StringComparison.Ordinal));
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationSession: EXIT match={(match == null ? "NULL" : match.Key)}");
        return match;
    }

    private MenuItemModel? FindRemoteConversationMenuItem(string sourceDeviceId, string stateId)
    {
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationMenuItem: ENTRY sourceDeviceId='{sourceDeviceId}' stateId='{stateId}'");
        if (string.IsNullOrWhiteSpace(sourceDeviceId) || string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning($"[REMOTE_BUSY_KEY] FindRemoteConversationMenuItem: EXIT (empty key)");
            return null;
        }

        var candidates = EnumerateMenuItems(_devicesMenuItem.Children)
            .Where(item => item.ViewType == "RemoteConversation")
            .ToList();
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationMenuItem: scanning {candidates.Count} RemoteConversation menu items");
        foreach (var item in candidates)
        {
            var deviceMatch = item.Device != null && string.Equals(item.Device.DeviceId, sourceDeviceId, StringComparison.Ordinal);
            var stateMatch = string.Equals(item.RemoteThreadId, stateId, StringComparison.Ordinal);
            AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationMenuItem: candidate label='{item.Label}' deviceId='{item.Device?.DeviceId}' remoteThreadId='{item.RemoteThreadId}' deviceMatch={deviceMatch} stateMatch={stateMatch} isProcessing={item.IsProcessing}");
        }

        var match = candidates.FirstOrDefault(item =>
            item.Device != null &&
            string.Equals(item.Device.DeviceId, sourceDeviceId, StringComparison.Ordinal) &&
            string.Equals(item.RemoteThreadId, stateId, StringComparison.Ordinal));
        AutomatonDebug.Log($"[REMOTE_BUSY_KEY] FindRemoteConversationMenuItem: EXIT match={(match == null ? "NULL" : $"label='{match.Label}'")}");
        return match;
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

    private void OnConnectionRuntimeStatusChanged(object? sender, EventArgs e)
    {
        if (_serviceProvider == null)
        {
            return;
        }

        var statusService = _serviceProvider.GetService(typeof(ConnectionRuntimeStatusService)) as ConnectionRuntimeStatusService;
        if (statusService == null)
        {
            return;
        }

        var status = statusService.Current;
        if (status.State == ConnectionRuntimeState.Connected || status.State == ConnectionRuntimeState.Listening)
        {
            _ = RefreshRemoteStateAfterResumeAsync($"connection {status.State}");
        }
    }

    private void OnApplicationResumed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log("[REMOTECHAT] Rebuilding local project menu after application resume");
            RebuildProjectsMenu();
        }, DispatcherPriority.Background);

        _ = RefreshRemoteStateAfterResumeAsync("application resume");
    }

    private async Task ReloadTreeAsync()
    {
        AutomatonDebug.Log("[REMOTECHAT] Manual reload requested");
        var projectId = _activeProject?.Id;
        var threadId = _activeChatThread?.Id;

        _suppressProjectMenuSelectionRestore++;
        try
        {
            if (ProjectsViewModel != null)
            {
                await ProjectsViewModel.ReloadAsync();
            }

            RebuildProjectsMenu();
        }
        finally
        {
            _suppressProjectMenuSelectionRestore--;
        }

        await RefreshRemoteStateAfterResumeAsync("manual reload", reloadCurrentRemoteConversation: false);
        await ReloadCurrentChatAsync(forceRefresh: true, projectId, threadId);
    }

    private async Task RefreshRemoteStateAfterResumeAsync(string reason, bool reloadCurrentRemoteConversation = true)
    {
        if (_remoteSessionService == null || _deviceTopologyService == null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _remoteFullRefreshInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            AutomatonDebug.Log($"[REMOTECHAT] Full remote refresh requested after {reason}");

            var remoteDevices = _deviceTopologyService.Devices
                .Where(device => !string.Equals(device.DeviceId, _localDeviceId, StringComparison.Ordinal))
                .ToList();

            foreach (var device in remoteDevices)
            {
                _remoteDeviceTreeRevisions[device.DeviceId] = 0;
                _remoteSessionService.SendGetTreeRequest(device.DeviceId, 0);
            }

            var session = _currentChatSession;
            if (reloadCurrentRemoteConversation && session?.IsRemoteConversation == true && session.RemoteDevice != null)
            {
                var stateId = GetConversationStateId(session);
                if (!string.IsNullOrWhiteSpace(stateId))
                {
                    _remoteConversationRevisions[$"{session.RemoteDevice.DeviceId}|{stateId}"] = 0;
                    await LoadConversationTranscriptAsync(
                        session,
                        GetConversationDisplayName(session),
                        silent: true,
                        forceRefresh: true,
                        suppressLoadingDialog: true,
                        preserveVisibleMessages: true).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[REMOTECHAT] Full remote refresh failed after {reason}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _remoteFullRefreshInFlight, 0);
        }
    }

    private void OnRemoteConversationStopRequested(object? sender, string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return;
        }

        AutomatonDebug.Log($"[REMOTE_STOP] OnRemoteConversationStopRequested: stateId={stateId}");

        // Find a local (non-remote) session matching this stateId. Only the host
        // device that's actually generating will have a live CancellationTokenSource.
        // Spectators will find nothing and no-op.
        ChatSessionState? hostSession = null;
        foreach (var session in _chatSessions.Values)
        {
            if (session.IsRemoteConversation)
            {
                continue;
            }
            if (string.Equals(GetConversationStateId(session), stateId, StringComparison.Ordinal))
            {
                hostSession = session;
                break;
            }
        }

        if (hostSession == null)
        {
            AutomatonDebug.Log($"[REMOTE_STOP] No local session for stateId={stateId}, ignoring (we are not the host)");
            return;
        }

        var cts = hostSession.GenerationCancellation;
        if (cts is null || cts.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[REMOTE_STOP] Local session for stateId={stateId} has no active generation, ignoring");
            return;
        }

        AutomatonDebug.LogWarning($"[REMOTE_STOP] Cancelling local generation for stateId={stateId} on remote request");
        hostSession.UserCancellationRequested = true;
        cts.Cancel();
    }
}
