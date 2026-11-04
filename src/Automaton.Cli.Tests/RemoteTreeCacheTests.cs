using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Tests for the CLI's remote tree cache: the per-peer thread cache that feeds
/// remote chats into the shell tree, fed by tree snapshots (push/poll) exactly
/// like the desktop's remote device browser.
/// </summary>
public sealed class RemoteTreeCacheTests
{
    [Fact]
    public void A_scoped_browser_polls_only_its_selected_peer_even_after_topology_changes()
    {
        var topology = new DeviceTopologyService(); var requests = new List<string>();
        using var cache = new RemoteTreeCache(null, topology, (id, _) => requests.Add(id), selectedPeerId: "selected");
        topology.UpdateTopology("relay", [new() { DeviceId = "selected" }, new() { DeviceId = "other" }]);
        cache.PollConnectedDevices();
        Assert.Equal(new[] { "selected" }, requests); Assert.False(cache.RequestDeviceTree("other"));
        topology.UpdateTopology("relay", [new() { DeviceId = "third" }, new() { DeviceId = "selected" }]);
        cache.PollConnectedDevices(); Assert.Equal(new[] { "selected", "selected" }, requests);
    }
    [Fact]
    public void Targeted_refresh_keeps_revision_and_only_contacts_selected_online_peer()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new() { DeviceId = "first" }, new() { DeviceId = "second" }, new() { DeviceId = "offline", Status = "offline" }]);
        var requests = new List<(string Id, long Revision)>();
        using var cache = new RemoteTreeCache(null, topology, (id, revision) => requests.Add((id, revision)));
        cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "second", Revision = 17, Snapshot = SnapshotWith(new RemoteTreeThreadItem { Id = "chat" }) });
        Assert.True(cache.RequestDeviceTree("second"));
        Assert.Equal(("second", 17L), Assert.Single(requests));
        Assert.False(cache.RequestDeviceTree("offline")); Assert.False(cache.RequestDeviceTree("missing"));
        topology.Clear(); Assert.False(cache.RequestDeviceTree("second"));
        Assert.Single(requests);
    }

    [Fact]
    public void Poll_skips_offline_and_disposal_prevents_further_requests()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new() { DeviceId = "online" }, new() { DeviceId = "connected", Status = "CONNECTED" }, new() { DeviceId = "offline", Status = "offline" }]);
        var requests = new List<string>();
        using var cache = new RemoteTreeCache(null, topology, (id, _) => requests.Add(id));
        cache.PollConnectedDevices(); Assert.Equal(new[] { "connected", "online" }, requests.Order().ToArray());
        cache.Dispose(); cache.PollConnectedDevices(); Assert.False(cache.RequestDeviceTree("online")); Assert.Equal(2, requests.Count);
        using var detached = new RemoteTreeCache(null, null, (_, _) => throw new Exception("Unexpected send"));
        Assert.False(detached.RequestDeviceTree("online"));
    }

    [Fact]
    public void Summary_distinguishes_missing_from_empty_and_reports_cached_counts()
    {
        using var cache = new RemoteTreeCache(null, null);
        Assert.Null(cache.GetSummary("peer"));
        cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "peer", SessionId = "new-session", IsEmpty = true, Snapshot = new() });
        Assert.Null(cache.GetSummary("peer")); // Revision/session bookkeeping is not a received tree.
        cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "peer", Revision = 3, Snapshot = new() {
            Projects = [new() { Id = "project", Name = "Example" }], Threads = [new() { Id = "chat", ProjectId = "project" }] } });
        Assert.Equal(new RemoteTreeSummary(1, 1, 3), cache.GetSummary("peer"));
        cache.ApplySnapshotForTest("empty", new()); Assert.Equal(new RemoteTreeSummary(0, 0, 1), cache.GetSummary("empty"));
    }

    private static RemoteTreeSnapshot SnapshotWith(params RemoteTreeThreadItem[] threads) => new()
    {
        Projects = [],
        Threads = threads.ToList()
    };

    [Fact]
    public void GetThreads_returns_empty_when_nothing_known()
    {
        using var cache = new RemoteTreeCache(null, null);
        Assert.Empty(cache.GetThreads("d1"));
    }

    [Fact]
    public void ApplySnapshot_publishes_threads_and_raises_changed()
    {
        using var cache = new RemoteTreeCache(null, null);
        var changed = 0;
        cache.Changed += () => changed++;

        cache.ApplySnapshotForTest("d1", SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat One", ProjectId = "p1" }));

        var thread = Assert.Single(cache.GetThreads("d1"));
        Assert.Equal("t1", thread.StateId);
        Assert.Equal("Chat One", thread.Name);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void ApplySnapshot_preserves_remote_project_metadata()
    {
        using var cache = new RemoteTreeCache(null, null);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [new RemoteTreeProjectItem { Id = "p1", Name = "Source", Path = "D:/dev/Source", ThreadCount = 2 }],
            Threads = []
        });

        var project = Assert.Single(cache.GetProjects("d1"));
        Assert.Equal("p1", project.ProjectId);
        Assert.Equal("Source", project.Name);
        Assert.Equal("D:/dev/Source", project.Path);
        Assert.Equal(2, project.ThreadCount);
    }

    [Fact]
    public void ApplySnapshot_skips_reapply_when_nothing_changed()
    {
        using var cache = new RemoteTreeCache(null, null);
        var snapshot = SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat One" });
        cache.ApplySnapshotForTest("d1", snapshot);

        var changed = 0;
        cache.Changed += () => changed++;
        cache.ApplySnapshotForTest("d1", snapshot);

        Assert.Equal(0, changed);
    }

    [Fact]
    public void ApplySnapshot_ignores_incomplete_snapshot_when_richer_cache_exists()
    {
        using var cache = new RemoteTreeCache(null, null);
        cache.ApplySnapshotForTest("d1", SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat One" }));

        // Projects advertise threads but the thread list is empty → keep the richer cache.
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [new RemoteTreeProjectItem { Id = "p1", ThreadCount = 3 }],
            Threads = []
        });

        Assert.Single(cache.GetThreads("d1"));
    }

    [Fact]
    public void GetThread_finds_by_state_id()
    {
        using var cache = new RemoteTreeCache(null, null);
        cache.ApplySnapshotForTest("d1", SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat One" }));

        Assert.NotNull(cache.GetThread("d1", "t1"));
        Assert.Null(cache.GetThread("d1", "missing"));
    }

    [Fact]
    public void Prune_removes_disconnected_devices()
    {
        var topology = new DeviceTopologyService();
        using var cache = new RemoteTreeCache(null, topology);

        cache.ApplySnapshotForTest("d1", SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat One" }));
        Assert.NotEmpty(cache.GetThreads("d1"));

        // Once d1 is connected, its cache survives topology updates.
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);
        Assert.NotEmpty(cache.GetThreads("d1"));

        // Disconnecting prunes the stale entry.
        topology.Clear();
        Assert.Empty(cache.GetThreads("d1"));
    }

    [Fact]
    public void TreeResponse_new_peer_session_resets_revision_and_requests_full_tree()
    {
        var requests = new List<(string DeviceId, long Revision)>();
        using var cache = new RemoteTreeCache(
            null,
            null,
            (deviceId, revision) => requests.Add((deviceId, revision)));

        cache.ApplyTreeResponseForTest(new TreeResponseEnvelope
        {
            SourceDeviceId = "d1",
            SessionId = "session-a",
            Revision = 7,
            Snapshot = SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Old chat" })
        });

        cache.ApplyTreeResponseForTest(new TreeResponseEnvelope
        {
            SourceDeviceId = "d1",
            SessionId = "session-b",
            Revision = 1,
            IsEmpty = true,
            Snapshot = new RemoteTreeSnapshot()
        });

        Assert.Contains(("d1", 0L), requests);
        Assert.Equal("t1", Assert.Single(cache.GetThreads("d1")).StateId);

        cache.ApplyTreeResponseForTest(new TreeResponseEnvelope
        {
            SourceDeviceId = "d1",
            SessionId = "session-b",
            Revision = 1,
            Snapshot = SnapshotWith(new RemoteTreeThreadItem { Id = "t2", Name = "New chat" })
        });

        Assert.Equal("t2", Assert.Single(cache.GetThreads("d1")).StateId);
    }

    [Fact]
    public void TreeResponse_unchanged_same_session_does_not_force_refetch()
    {
        var requests = new List<(string DeviceId, long Revision)>();
        using var cache = new RemoteTreeCache(
            null,
            null,
            (deviceId, revision) => requests.Add((deviceId, revision)));

        cache.ApplyTreeResponseForTest(new TreeResponseEnvelope
        {
            SourceDeviceId = "d1",
            SessionId = "session-a",
            Revision = 4,
            Snapshot = SnapshotWith(new RemoteTreeThreadItem { Id = "t1", Name = "Chat" })
        });
        requests.Clear();

        cache.ApplyTreeResponseForTest(new TreeResponseEnvelope
        {
            SourceDeviceId = "d1",
            SessionId = "session-a",
            Revision = 4,
            IsEmpty = true,
            Snapshot = new RemoteTreeSnapshot()
        });

        Assert.Empty(requests);
        Assert.Single(cache.GetThreads("d1"));
    }
}
