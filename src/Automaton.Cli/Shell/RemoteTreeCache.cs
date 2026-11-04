using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Shell;

/// <summary>
/// A remote conversation (chat thread) advertised by a connected peer device
/// via its tree snapshot. The advertised thread id can be an alias for the
/// peer's canonical saved-state key; activation validates that mapping.
/// </summary>
internal sealed record RemoteProjectInfo(string ProjectId, string Name, string Path, int ThreadCount);
internal sealed record RemoteTreeSummary(int Projects, int Chats, long Revision);

internal sealed record RemoteThreadInfo(
    string StateId,
    string Name,
    string ProjectId,
    string ProjectName,
    string ProjectPath,
    bool AutomationEnabled,
    string LastModifiedAt);

/// <summary>
/// CLI-side cache of every connected peer's project/thread tree, fed the same
/// way the desktop client feeds its remote device browser
/// (<c>MainWindowViewModel.Remote.cs</c>):
/// <list type="bullet">
/// <item>push snapshots via <see cref="RemoteSessionService.TreeSnapshotReceived"/>;</item>
/// <item>request/response polling via <c>SendGetTreeRequest</c> +
/// <see cref="RemoteSessionService.TreeResponseReceived"/>;</item>
/// <item>live renames/status via <see cref="RemoteSessionService.ConversationUpdatedReceived"/>.</item>
/// </list>
/// The shell calls <see cref="PollConnectedDevices"/> on its periodic tree-refresh
/// tick, then reads <see cref="GetThreads"/> when building the tree. All events
/// fire on socket threads, so state is guarded by a lock and
/// <see cref="Changed"/> handlers must marshal onto the UI thread themselves.
/// </summary>
internal sealed partial class RemoteTreeCache : IDisposable
{
    private readonly object _lock = new();
    private readonly RemoteSessionService? _remoteSessions;
    private readonly DeviceTopologyService? _topology;
    private readonly Action<string, long>? _sendTreeRequest;
    private readonly string _localDeviceId;
    private readonly Dictionary<string, DeviceTreeState> _byDevice = new(StringComparer.Ordinal);
    private bool _disposed;
    private readonly RemoteTreeCacheLimits _limits;
    private long _bytes;
    private string? _capacityNotice;

    private sealed class DeviceTreeState
    {
        public string? SessionId;
        public long Revision;
        public bool HasSnapshot;
        public bool NeedsFullSnapshot;
        public string? Notice;
        public long Bytes;
        public List<RemoteProjectInfo> Projects = [];
        public List<RemoteThreadInfo> Threads = [];
    }

    /// <summary>Raised (on a socket thread) when the cached tree changed or was pruned.</summary>
    public event Action? Changed;
    private readonly string? _selectedPeerId;

    public RemoteTreeCache(
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        Action<string, long>? sendTreeRequest = null,
        RemoteTreeCacheLimits? limits = null,
        string? selectedPeerId = null)
    {
        _remoteSessions = remoteSessions;
        _topology = topology;
        _selectedPeerId = selectedPeerId;
        _limits = limits ?? new();
        if (_limits.Peers <= 0 || _limits.Projects <= 0 || _limits.Threads <= 0 || _limits.PeerBytes < StateBytes || _limits.Bytes < StateBytes) throw new ArgumentOutOfRangeException(nameof(limits));
        _sendTreeRequest = sendTreeRequest ?? (remoteSessions == null
            ? null
            : (deviceId, revision) => remoteSessions.SendGetTreeRequest(deviceId, revision));
        _localDeviceId = remoteSessions?.LocalDeviceId ?? string.Empty;

        if (remoteSessions != null)
        {
            remoteSessions.TreeSnapshotReceived += OnTreeSnapshotReceived;
            remoteSessions.TreeResponseReceived += OnTreeResponseReceived;
            remoteSessions.ConversationUpdatedReceived += OnConversationUpdatedReceived;
            remoteSessions.SessionsChanged += OnSessionsChanged;
        }

        if (topology != null)
        {
            topology.TopologyChanged += OnTopologyChanged;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true; _byDevice.Clear(); _bytes = 0; _capacityNotice = null;
        }
        if (_remoteSessions != null)
        {
            _remoteSessions.TreeSnapshotReceived -= OnTreeSnapshotReceived;
            _remoteSessions.TreeResponseReceived -= OnTreeResponseReceived;
            _remoteSessions.ConversationUpdatedReceived -= OnConversationUpdatedReceived;
            _remoteSessions.SessionsChanged -= OnSessionsChanged;
        }

        if (_topology != null)
        {
            _topology.TopologyChanged -= OnTopologyChanged;
        }
    }

    /// <summary>
    /// The chat threads the peer <paramref name="deviceId"/> advertised in its
    /// most recent tree snapshot (empty when none are known yet).
    /// </summary>
    public IReadOnlyList<RemoteThreadInfo> GetThreads(string deviceId)
    {
        lock (_lock)
        {
            return _byDevice.TryGetValue(deviceId, out var state)
                ? state.Threads.ToList()
                : [];
        }
    }

    public IReadOnlyList<RemoteProjectInfo> GetProjects(string deviceId)
    {
        lock (_lock)
        {
            return _byDevice.TryGetValue(deviceId, out var state)
                ? state.Projects.ToList()
                : [];
        }
    }

    internal RemoteTreeSummary? GetSummary(string deviceId)
    {
        lock (_lock) return _byDevice.TryGetValue(deviceId, out var state) && state.HasSnapshot
            ? new(state.Projects.Count, state.Threads.Count, state.Revision) : null;
    }

    /// <summary>Finds one advertised thread by state id, or null.</summary>
    public RemoteThreadInfo? GetThread(string deviceId, string stateId)
    {
        lock (_lock)
        {
            if (!_byDevice.TryGetValue(deviceId, out var state))
            {
                return null;
            }

            return state.Threads.FirstOrDefault(t =>
                string.Equals(t.StateId, stateId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Test hook: applies a snapshot as if it arrived via get_tree.</summary>
    internal void ApplySnapshotForTest(string deviceId, RemoteTreeSnapshot snapshot)
    {
        ApplySnapshot(deviceId, 1, snapshot, updateTrackedRevision: true);
    }

    /// <summary>Test hook: applies a request/response envelope.</summary>
    internal void ApplyTreeResponseForTest(TreeResponseEnvelope envelope) => OnTreeResponseReceived(this, envelope);

    /// <summary>
    /// Sends a <c>get_tree</c> request to every connected non-self device,
    /// carrying the last revision we know so the peer can answer with only the
    /// deltas (or a full snapshot after a peer restart). Mirrors the desktop's
    /// polling timer; called from the shell's 5 s tree-refresh tick.
    /// </summary>
    public void PollConnectedDevices()
    {
        foreach (var device in _topology?.Devices ?? []) RequestDeviceTree(device.DeviceId);
    }

    /// <summary>Requests only this connected peer, retaining its incremental revision.</summary>
    internal bool RequestDeviceTree(string deviceId)
    {
        if (_selectedPeerId != null && deviceId != _selectedPeerId) return false;
        if (_disposed || _sendTreeRequest == null || _topology == null || string.IsNullOrWhiteSpace(deviceId) ||
            string.Equals(deviceId, _localDeviceId, StringComparison.Ordinal) ||
            !_topology.Devices.Any(device => device.DeviceId == deviceId &&
                device.Status?.ToLowerInvariant() is "online" or "connected")) return false;
        long revision;
        lock (_lock) revision = _byDevice.TryGetValue(deviceId, out var state) && !state.NeedsFullSnapshot ? state.Revision : 0;
        _sendTreeRequest(deviceId, revision);
        return true;
    }

    private void OnTreeSnapshotReceived(object? sender, RemoteTreeSnapshotEnvelope envelope)
    {
        // Broadcast tree_snapshot messages carry their own sequence number; it must
        // not be fed back as a get_tree revision (same rule as the desktop).
        ApplySnapshot(envelope.SourceDeviceId, envelope.Sequence, envelope.Snapshot, updateTrackedRevision: false);
    }

    private void OnTreeResponseReceived(object? sender, TreeResponseEnvelope envelope)
    {
        if (envelope == null) return;
        ApplySnapshot(envelope.SourceDeviceId, envelope.Revision, envelope.Snapshot, true, envelope.SessionId, envelope.IsEmpty);
    }

    private void OnConversationUpdatedReceived(object? sender, RemoteConversationUpdatedEnvelope envelope)
    {
        if (envelope == null || !Identity(envelope.SourceDeviceId, 128) || !Identity(envelope.StateId))
        {
            return;
        }

        // Live rename/status: refresh the thread display name (and any busy state)
        // without waiting for the next snapshot.
        var changed = false;
        lock (_lock)
        {
            if (_disposed || !_byDevice.TryGetValue(envelope.SourceDeviceId, out var state))
            {
                return;
            }

            var index = state.Threads.FindIndex(t =>
                string.Equals(t.StateId, envelope.StateId, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || string.IsNullOrWhiteSpace(envelope.DisplayName))
            {
                return;
            }

            var existing = state.Threads[index];
            if (envelope.DisplayName.Length > 4096 || !FitsReplacement(state, 2L * (envelope.DisplayName.Length - existing.Name.Length)))
            {
                const string notice = "Live tree update exceeds the cache limit; cached names may be stale. Refresh this device.";
                changed = state.Notice != notice; state.Notice = notice;
                state.NeedsFullSnapshot = true;
            }
            else if (existing.Name != envelope.DisplayName)
            {
                var difference = 2L * (envelope.DisplayName.Length - existing.Name.Length);
                state.Threads[index] = existing with { Name = envelope.DisplayName };
                state.Bytes += difference; _bytes += difference; changed = true;
            }
        }

        if (changed) Changed?.Invoke();
    }

    private void OnSessionsChanged(object? sender, EventArgs e)
    {
        // Sessions open/close — the tree's Remote Sessions group changes.
        Changed?.Invoke();
    }

    private void OnTopologyChanged(object? sender, EventArgs e)
    {
        PruneDisconnected();
        Changed?.Invoke();
    }

    private void ApplySnapshot(string deviceId, long revision, RemoteTreeSnapshot? snapshot, bool updateTrackedRevision, string? sessionId = null, bool empty = false)
    {
        if (!Identity(deviceId, 128)) return;
        bool changed = false, requestFull = false;
        lock (_lock)
        {
            if (_disposed) return;
            if (!_byDevice.TryGetValue(deviceId, out var state))
            {
                if (_byDevice.Count >= _limits.Peers || StateBytes > _limits.Bytes - _bytes)
                {
                    changed = _capacityNotice == null;
                    _capacityNotice = "Remote tree cache is full. Disconnect unused peers and refresh this device.";
                    goto Finished;
                }
                state = new DeviceTreeState { Bytes = StateBytes }; _byDevice[deviceId] = state; _bytes += StateBytes;
            }
            // Only a matching explicit peer session proves revision ordering.
            // Legacy replies without session ids retain their existing behavior.
            if (updateTrackedRevision && !string.IsNullOrWhiteSpace(sessionId) && state.SessionId == sessionId && revision >= 0 && revision < state.Revision) return;
            long bytes = StateBytes;
            var error = revision < 0 || sessionId?.Length > 128 ? "Remote tree has invalid revision/session metadata." : Validate(snapshot, out bytes);
            if (error != null)
            {
                var notice = error + " Cached tree may be stale. Refresh this device.";
                changed = state.Notice != notice; state.Notice = notice; state.NeedsFullSnapshot = true;
                goto Finished;
            }
            if (!FitsReplacement(state, bytes - state.Bytes))
            {
                const string notice = "Remote tree exceeds the cache byte limit. Cached tree may be stale. Refresh this device.";
                changed = state.Notice != notice; state.Notice = notice; state.NeedsFullSnapshot = true;
                goto Finished;
            }
            var sessionChanged = !string.IsNullOrWhiteSpace(sessionId) && state.SessionId != sessionId;
            if (empty)
            {
                if (sessionChanged)
                {
                    state.SessionId = sessionId; state.Revision = 0; state.NeedsFullSnapshot = true;
                    state.Notice = "Peer session changed; cached tree may be stale. Refreshing this device.";
                    changed = true; requestFull = true;
                }
                else if (!state.HasSnapshot && !state.NeedsFullSnapshot)
                {
                    state.NeedsFullSnapshot = true; state.Notice = "Peer returned an unchanged tree before a snapshot was received. Refreshing this device.";
                    changed = true; requestFull = true;
                }
                goto Finished;
            }
            var incomplete = snapshot!.Projects.Any(project => project.ThreadCount > 0) && snapshot.Threads.Count == 0;
            const string incompleteNotice = "Peer returned an incomplete tree. Cached tree may be stale. Refresh this device.";
            if (incomplete && state.Threads.Count > 0)
            {
                changed = state.Notice != incompleteNotice; state.Notice = incompleteNotice; state.NeedsFullSnapshot = true;
                goto Finished;
            }
            var projects = snapshot.Projects.Select(project => new RemoteProjectInfo(project.Id, project.Name ?? "", project.Path ?? "", project.ThreadCount)).OrderBy(project => project.ProjectId, StringComparer.Ordinal).ToList();
            var threads = snapshot.Threads.Select(thread => new RemoteThreadInfo(thread.Id, string.IsNullOrWhiteSpace(thread.Name) ? "Untitled" : thread.Name, thread.ProjectId ?? "", thread.ProjectName ?? "", thread.ProjectPath ?? "", thread.AutomationEnabled, thread.LastModifiedAt ?? "")).OrderBy(thread => thread.StateId, StringComparer.Ordinal).ToList();
            var nextNotice = incomplete ? incompleteNotice : null;
            changed = state.Notice != nextNotice || !state.HasSnapshot || !state.Projects.SequenceEqual(projects) || !state.Threads.SequenceEqual(threads);
            if (sessionChanged) { state.SessionId = sessionId; state.Revision = 0; }
            if (updateTrackedRevision) state.Revision = revision;
            state.HasSnapshot = true; state.Notice = nextNotice; state.NeedsFullSnapshot = incomplete;
            _bytes += bytes - state.Bytes; state.Bytes = bytes; state.Projects = projects; state.Threads = threads;
        Finished:;
        }
        if (changed) Changed?.Invoke();
        if (requestFull) _sendTreeRequest?.Invoke(deviceId, 0);
    }

    private void PruneDisconnected()
    {
        var connected = _topology?.Devices
            .Select(device => device.DeviceId)
            .ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);

        lock (_lock)
        {
            foreach (var stale in _byDevice.Keys
                .Where(id => !connected.Contains(id) && !string.Equals(id, _localDeviceId, StringComparison.Ordinal))
                .ToList())
            {
                _bytes -= _byDevice[stale].Bytes;
                _byDevice.Remove(stale);
            }
            if (_byDevice.Count < _limits.Peers && _bytes <= _limits.Bytes - StateBytes) _capacityNotice = null;
        }
    }
}
