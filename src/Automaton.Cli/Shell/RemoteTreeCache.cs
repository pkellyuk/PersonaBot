using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Shell;

/// <summary>
/// A remote conversation (chat thread) advertised by a connected peer device
/// via its tree snapshot. Thread id == the conversation state id on the peer.
/// </summary>
internal sealed record RemoteProjectInfo(string ProjectId, string Name, string Path, int ThreadCount);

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
internal sealed class RemoteTreeCache : IDisposable
{
    private readonly object _lock = new();
    private readonly RemoteSessionService? _remoteSessions;
    private readonly DeviceTopologyService? _topology;
    private readonly Action<string, long>? _sendTreeRequest;
    private readonly string _localDeviceId;
    private readonly Dictionary<string, DeviceTreeState> _byDevice = new(StringComparer.Ordinal);
    private bool _disposed;

    private sealed class DeviceTreeState
    {
        public string? SessionId;
        public long Revision;
        public string? Fingerprint;
        public List<RemoteProjectInfo> Projects = [];
        public List<RemoteThreadInfo> Threads = [];
    }

    /// <summary>Raised (on a socket thread) when the cached tree changed or was pruned.</summary>
    public event Action? Changed;

    public RemoteTreeCache(
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        Action<string, long>? sendTreeRequest = null)
    {
        _remoteSessions = remoteSessions;
        _topology = topology;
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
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
        var topology = _topology;
        var sendTreeRequest = _sendTreeRequest;
        if (sendTreeRequest == null || topology == null)
        {
            return;
        }

        var connected = topology.Devices
            .Where(device => !string.Equals(device.DeviceId, _localDeviceId, StringComparison.Ordinal))
            .ToList();

        foreach (var device in connected)
        {
            long revision;
            lock (_lock)
            {
                _byDevice.TryGetValue(device.DeviceId, out var state);
                revision = state?.Revision ?? 0;
            }

            sendTreeRequest(device.DeviceId, revision);
        }
    }

    private void OnTreeSnapshotReceived(object? sender, RemoteTreeSnapshotEnvelope envelope)
    {
        // Broadcast tree_snapshot messages carry their own sequence number; it must
        // not be fed back as a get_tree revision (same rule as the desktop).
        ApplySnapshot(envelope.SourceDeviceId, envelope.Sequence, envelope.Snapshot, updateTrackedRevision: false);
    }

    private void OnTreeResponseReceived(object? sender, TreeResponseEnvelope envelope)
    {
        if (envelope == null || envelope.Snapshot == null)
        {
            return;
        }

        var sessionChanged = false;
        var cacheMissingAtTrackedRevision = false;
        lock (_lock)
        {
            if (!_byDevice.TryGetValue(envelope.SourceDeviceId, out var state))
            {
                state = new DeviceTreeState();
                _byDevice[envelope.SourceDeviceId] = state;
            }

            if (!string.IsNullOrWhiteSpace(envelope.SessionId) &&
                !string.Equals(state.SessionId, envelope.SessionId, StringComparison.Ordinal))
            {
                state.SessionId = envelope.SessionId;
                state.Revision = 0;
                sessionChanged = true;
            }

            cacheMissingAtTrackedRevision = state.Threads.Count == 0 && state.Revision > 0;
        }

        if (envelope.IsEmpty)
        {
            if (sessionChanged || cacheMissingAtTrackedRevision)
            {
                _sendTreeRequest?.Invoke(envelope.SourceDeviceId, 0);
            }

            return;
        }

        ApplySnapshot(envelope.SourceDeviceId, envelope.Revision, envelope.Snapshot, updateTrackedRevision: true);
    }

    private void OnConversationUpdatedReceived(object? sender, RemoteConversationUpdatedEnvelope envelope)
    {
        if (envelope == null || string.IsNullOrWhiteSpace(envelope.StateId))
        {
            return;
        }

        // Live rename/status: refresh the thread display name (and any busy state)
        // without waiting for the next snapshot.
        lock (_lock)
        {
            if (!_byDevice.TryGetValue(envelope.SourceDeviceId, out var state))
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
            state.Threads[index] = existing with { Name = envelope.DisplayName };
            state.Fingerprint = null; // force re-render
        }

        Changed?.Invoke();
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

    private void ApplySnapshot(string deviceId, long revision, RemoteTreeSnapshot? snapshot, bool updateTrackedRevision)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || snapshot == null)
        {
            return;
        }

        var projects = snapshot.Projects
            .Where(project => !string.IsNullOrWhiteSpace(project.Id))
            .Select(project => new RemoteProjectInfo(
                project.Id,
                project.Name,
                project.Path,
                project.ThreadCount))
            .ToList();

        var threads = snapshot.Threads
            .Where(t => !string.IsNullOrWhiteSpace(t.Id))
            .Select(t => new RemoteThreadInfo(
                t.Id,
                string.IsNullOrWhiteSpace(t.Name) ? "Untitled" : t.Name,
                t.ProjectId,
                t.ProjectName,
                t.ProjectPath,
                t.AutomationEnabled,
                t.LastModifiedAt))
            .ToList();

        // Guard against an incomplete snapshot (projects advertise threads but the
        // thread list came back empty) when we already have a richer cache.
        var projectsAdvertiseThreads = snapshot.Projects.Any(p => p.ThreadCount > 0);

        lock (_lock)
        {
            if (!_byDevice.TryGetValue(deviceId, out var state))
            {
                state = new DeviceTreeState();
                _byDevice[deviceId] = state;
            }

            if (projectsAdvertiseThreads && threads.Count == 0 && state.Threads.Count > 0)
            {
                return;
            }

            if (updateTrackedRevision)
            {
                state.Revision = revision;
            }

            var fingerprint = ComputeFingerprint(projects, threads);
            if (string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal) &&
                state.Projects.Count == projects.Count && state.Threads.Count == threads.Count)
            {
                return;
            }

            state.Fingerprint = fingerprint;
            state.Projects = projects;
            state.Threads = threads;
        }

        Changed?.Invoke();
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
                _byDevice.Remove(stale);
            }
        }
    }

    private static string ComputeFingerprint(List<RemoteProjectInfo> projects, List<RemoteThreadInfo> threads)
    {
        var projectPart = string.Join(';', projects
            .OrderBy(project => project.ProjectId, StringComparer.Ordinal)
            .Select(project => $"P:{project.ProjectId}|{project.Name}|{project.Path}|{project.ThreadCount}"));
        var threadPart = string.Join(';', threads
            .OrderBy(thread => thread.StateId, StringComparer.Ordinal)
            .Select(thread => $"T:{thread.StateId}|{thread.Name}|{thread.ProjectId}|{thread.ProjectName}|{thread.ProjectPath}|{thread.AutomationEnabled}|{thread.LastModifiedAt}"));
        return $"{projectPart}#{threadPart}";
    }
}
