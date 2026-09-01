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
