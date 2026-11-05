using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class RemoteTreeBoundsTests
{
    private static RemoteTreeSnapshot Tree(string name = "Chat", string project = "project") => new()
    {
        Projects = [new() { Id = project, Name = project, ThreadCount = 1 }],
        Threads = [new() { Id = "chat", Name = name, ProjectId = project }]
    };
    private static void Apply(RemoteTreeCache cache, string peer, RemoteTreeSnapshot snapshot, long revision = 7, string session = "session") =>
        cache.ApplyTreeResponseForTest(new() { SourceDeviceId = peer, Revision = revision, SessionId = session, Snapshot = snapshot });

    [Fact]
    public void Structural_comparison_distinguishes_delimiters_in_names_and_paths()
    {
        using var cache = new RemoteTreeCache(null, null); var changes = 0; cache.Changed += () => changes++;
        Apply(cache, "peer", new() { Projects = [new() { Id = "project", Name = "a|b", Path = "c" }] });
        Apply(cache, "peer", new() { Projects = [new() { Id = "project", Name = "a", Path = "b|c" }] }, 8);
        var project = Assert.Single(cache.GetProjects("peer")); Assert.Equal("a", project.Name); Assert.Equal("b|c", project.Path); Assert.Equal(2, changes);
    }
    [Fact]
    public void Older_reply_in_same_explicit_session_does_not_replace_newer_tree_but_restart_can_reset_revision()
    {
        using var cache = new RemoteTreeCache(null, null); Apply(cache, "peer", Tree("Current"), 9);
        Apply(cache, "peer", Tree("Late"), 8); Assert.Equal("Current", Assert.Single(cache.GetThreads("peer")).Name); Assert.Null(cache.GetNotice("peer"));
        Apply(cache, "peer", Tree("Restarted"), 1, "new-session"); Assert.Equal("Restarted", Assert.Single(cache.GetThreads("peer")).Name); Assert.Equal(1, cache.GetSummary("peer")!.Revision);
    }
    [Fact]
    public void Inferred_projects_are_included_in_project_capacity()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(Projects: 1)); Apply(cache, "peer", Tree());
        var snapshot = Tree(); snapshot.Threads.Add(new() { Id = "extra", ProjectId = "missing-project" });
        Apply(cache, "peer", snapshot, 8); Assert.Single(cache.GetThreads("peer")); Assert.Contains("project count limit", cache.GetNotice("peer"));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("path")]
    [InlineData("thread-id")]
    [InlineData("duplicate-thread")]
    [InlineData("duplicate-project")]
    [InlineData("null-list")]
    [InlineData("null-row")]
    [InlineData("negative-count")]
    public void Invalid_snapshot_preserves_last_good_tree_and_revision_and_marks_it_stale(string invalid)
    {
        using var cache = new RemoteTreeCache(null, null); Apply(cache, "peer", Tree()); var bytes = cache.Retained.Bytes;
        var snapshot = Tree("Unaccepted");
        switch (invalid)
        {
            case "name": snapshot.Threads[0].Name = new('x', 4097); break;
            case "path": snapshot.Projects[0].Path = new('x', 32769); break;
            case "thread-id": snapshot.Threads[0].Id = new('x', 2049); break;
            case "duplicate-thread": snapshot.Threads.Add(new() { Id = "CHAT" }); break;
            case "duplicate-project": snapshot.Projects.Add(new() { Id = "PROJECT" }); break;
            case "null-list": snapshot.Threads = null!; break;
            case "null-row": snapshot.Projects.Add(null!); break;
            case "negative-count": snapshot.Projects[0].ThreadCount = -1; break;
        }
        Apply(cache, "peer", snapshot, 99, "unaccepted-session");
        Assert.Equal("Chat", Assert.Single(cache.GetThreads("peer")).Name); Assert.Equal(7, cache.GetSummary("peer")!.Revision);
        Assert.Equal(bytes, cache.Retained.Bytes); Assert.Contains("stale", cache.GetNotice("peer"));
        Apply(cache, "peer", Tree("Recovered"), 8);
        Assert.Null(cache.GetNotice("peer")); Assert.Equal("Recovered", Assert.Single(cache.GetThreads("peer")).Name); Assert.Equal(8, cache.GetSummary("peer")!.Revision);
    }

    [Fact]
    public void Count_limit_is_atomic_and_repeated_refusal_emits_only_one_notice()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(Threads: 1)); Apply(cache, "peer", Tree());
        var changes = 0; cache.Changed += () => changes++;
        var oversized = Tree(); oversized.Threads.Add(new() { Id = "second" });
        for (var index = 0; index < 500; index++) Apply(cache, "peer", oversized, 99);
        Assert.Equal(1, changes); Assert.Single(cache.GetThreads("peer")); Assert.Contains("count limit", cache.GetNotice("peer"));
    }

    [Fact]
    public void Peer_capacity_and_disconnection_pruning_release_accounted_storage()
    {
        var topology = new DeviceTopologyService(); using var cache = new RemoteTreeCache(null, topology, limits: new(Peers: 2));
        Apply(cache, "first", Tree()); Apply(cache, "second", Tree()); var bytes = cache.Retained.Bytes;
        for (var index = 0; index < 1000; index++) Apply(cache, "overflow-" + index, Tree());
        Assert.Equal(2, cache.Retained.Peers); Assert.Equal(bytes, cache.Retained.Bytes); Assert.Contains("full", cache.GetNotice("overflow-1"));
        topology.UpdateTopology("master", [new() { DeviceId = "second" }, new() { DeviceId = "third" }]);
        Assert.Equal(1, cache.Retained.Peers); Assert.True(cache.Retained.Bytes < bytes); Assert.Null(cache.GetNotice("third"));
        Apply(cache, "third", Tree()); Assert.Single(cache.GetThreads("third")); Assert.Equal(2, cache.Retained.Peers);
        topology.Clear(); Assert.Equal((0, 0L), cache.Retained);
    }

    [Fact]
    public void Aggregate_and_per_peer_byte_limits_do_not_evict_other_good_trees()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(PeerBytes: 4096, Bytes: 6000));
        Apply(cache, "first", Tree()); Apply(cache, "second", Tree()); var bytes = cache.Retained.Bytes;
        Apply(cache, "first", Tree(new string('x', 1500)), 8);
        Assert.Equal("Chat", Assert.Single(cache.GetThreads("first")).Name); Assert.Equal("Chat", Assert.Single(cache.GetThreads("second")).Name);
        Assert.Equal(bytes, cache.Retained.Bytes); Assert.Contains("byte limit", cache.GetNotice("first")); Assert.Null(cache.GetNotice("second"));
        Apply(cache, "new", Tree()); Assert.Empty(cache.GetThreads("new")); Assert.Equal(2, cache.Retained.Peers); Assert.True(cache.Retained.Bytes <= 6000);
    }

    [Fact]
    public void Global_replacement_limit_is_checked_even_when_each_peer_fits()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(PeerBytes: 8192, Bytes: 6000));
        Apply(cache, "first", Tree()); Apply(cache, "second", Tree()); var bytes = cache.Retained.Bytes;
        Apply(cache, "first", Tree(new string('x', 500)), 8);
        Assert.Equal(bytes, cache.Retained.Bytes); Assert.Equal(7, cache.GetSummary("first")!.Revision); Assert.Contains("byte limit", cache.GetNotice("first"));
    }

    [Fact]
    public void Rejected_tree_forces_next_targeted_poll_to_request_full_data_until_recovered()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "peer" }]);
        var requests = new List<long>(); using var cache = new RemoteTreeCache(null, topology, (_, revision) => requests.Add(revision));
        Apply(cache, "peer", Tree()); cache.RequestDeviceTree("peer"); Assert.Equal(7, Assert.Single(requests));
        Apply(cache, "peer", Tree(new string('x', 4097)), 99); cache.RequestDeviceTree("peer"); Assert.Equal(0, requests[^1]);
        Apply(cache, "peer", Tree("Recovered"), 8); cache.RequestDeviceTree("peer"); Assert.Equal(8, requests[^1]);
    }

    [Fact]
    public void Legitimate_empty_tree_is_not_refetched_in_a_loop()
    {
        var requests = new List<long>(); using var cache = new RemoteTreeCache(null, null, (_, revision) => requests.Add(revision));
        Apply(cache, "peer", new(), 7);
        for (var index = 0; index < 100; index++) cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "peer", SessionId = "session", Revision = 7, IsEmpty = true });
        Assert.Empty(requests); Assert.Equal(new RemoteTreeSummary(0, 0, 7), cache.GetSummary("peer")); Assert.Null(cache.GetNotice("peer"));
    }

    [Fact]
    public void Initial_project_only_partial_snapshot_keeps_project_metadata_but_polls_full_until_chats_arrive()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "peer" }]);
        var requests = new List<long>(); using var cache = new RemoteTreeCache(null, topology, (_, revision) => requests.Add(revision));
        var partial = Tree(); partial.Threads.Clear(); Apply(cache, "peer", partial);
        Assert.Single(cache.GetProjects("peer")); Assert.NotNull(cache.GetNotice("peer")); cache.RequestDeviceTree("peer"); Assert.Equal(0, Assert.Single(requests));
        cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "peer", Revision = 7, SessionId = "session", IsEmpty = true });
        cache.RequestDeviceTree("peer"); Assert.Equal(0, requests[^1]);
        Apply(cache, "peer", Tree(), 8); cache.RequestDeviceTree("peer"); Assert.Equal(8, requests[^1]); Assert.Null(cache.GetNotice("peer"));
    }

    [Fact]
    public void Unchanged_reply_without_any_snapshot_requests_full_once_and_remains_bounded()
    {
        var requests = new List<long>(); using var cache = new RemoteTreeCache(null, null, (_, revision) => requests.Add(revision));
        for (var index = 0; index < 100; index++) cache.ApplyTreeResponseForTest(new() { SourceDeviceId = "peer", IsEmpty = true });
        Assert.Equal(0, Assert.Single(requests)); Assert.Null(cache.GetSummary("peer")); Assert.NotNull(cache.GetNotice("peer")); Assert.Equal(1, cache.Retained.Peers);
    }

    [Fact]
    public void Live_rename_charges_storage_and_identical_stream_updates_do_not_rebuild_tree()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(PeerBytes: 4096)); Apply(cache, "peer", Tree());
        var bytes = cache.Retained.Bytes; var changes = 0; cache.Changed += () => changes++;
        for (var index = 0; index < 1000; index++) cache.ApplyUpdateForTest(new() { SourceDeviceId = "peer", StateId = "chat", DisplayName = "Chat" });
        Assert.Equal(0, changes); Assert.Equal(bytes, cache.Retained.Bytes);
        cache.ApplyUpdateForTest(new() { SourceDeviceId = "peer", StateId = "chat", DisplayName = "Longer chat" });
        Assert.Equal(1, changes); Assert.Equal(bytes + 2 * ("Longer chat".Length - "Chat".Length), cache.Retained.Bytes);
        for (var index = 0; index < 500; index++) cache.ApplyUpdateForTest(new() { SourceDeviceId = "peer", StateId = "chat", DisplayName = new string('x', 4096) });
        Assert.Equal(2, changes); Assert.Equal("Longer chat", Assert.Single(cache.GetThreads("peer")).Name); Assert.NotNull(cache.GetNotice("peer"));
    }

    [Fact]
    public async Task Concurrent_refresh_and_atomic_views_never_mix_project_and_chat_snapshots()
    {
        using var cache = new RemoteTreeCache(null, null); Apply(cache, "peer", Tree(project: "first"));
        var writer = Task.Run(() => { for (var index = 0; index < 3000; index++) Apply(cache, "peer", Tree(project: index % 2 == 0 ? "first" : "second"), index + 8); });
        for (var index = 0; index < 3000; index++)
        {
            var view = cache.GetView("peer"); Assert.Equal(Assert.Single(view.Projects).ProjectId, Assert.Single(view.Threads).ProjectId);
        }
        await writer; Assert.True(cache.Retained.Bytes <= 64L * 1024 * 1024);
        var detached = cache.GetView("peer"); Apply(cache, "peer", Tree(project: "final"), 4000); Assert.NotEqual("final", Assert.Single(detached.Projects).ProjectId);
        Assert.Equal("final", Assert.Single(cache.GetView("peer").Projects).ProjectId);
    }

    [Fact]
    public void Concurrent_peer_churn_and_disposal_keep_accounting_bounded_and_drop_all_state()
    {
        using var cache = new RemoteTreeCache(null, null, limits: new(Peers: 4, PeerBytes: 4096, Bytes: 12000));
        Parallel.For(0, 5000, index => { Apply(cache, "peer-" + index % 8, Tree("Chat " + index)); var retained = cache.Retained; Assert.InRange(retained.Peers, 0, 4); Assert.InRange(retained.Bytes, 0, 12000); });
        cache.Dispose(); Assert.Equal((0, 0L), cache.Retained);
        Apply(cache, "after", Tree()); cache.ApplyUpdateForTest(new() { SourceDeviceId = "after", StateId = "chat", DisplayName = "Ignored" }); Assert.Equal((0, 0L), cache.Retained);
    }
}
