using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Interfaces;
using System.Collections.Concurrent;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class PeerChatRenameTests
{
    private sealed class NoCommands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Remote rename must never execute a local command.");
    }

    [Fact]
    public async Task Actual_session_adapter_sends_native_targeted_frames_and_accepts_tree_response_events()
    {
        using var sessions = new RemoteSessionService(new DeviceIdentityService(), new NoCommands(), null, null, null, null);
        var wire = new Wire(); var target = wire.Target;
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master-fixture", [new() { DeviceId = target.DeviceId }]);
        var frames = new ConcurrentQueue<ConnectionEnvelope>(); var unexpectedCalls = new ConcurrentQueue<string>(); var renamed = false;
        sessions.OutboundMessageCreated += (_, text) =>
        {
            var frame = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (frame.Type is ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.ToolInvoke) unexpectedCalls.Enqueue(frame.Type);
            // Other fixtures can raise shared tree/conversation broadcasts. They are not adapter requests.
            if (frame.Type is not (ConnectionMessageTypes.GetTree or ConnectionMessageTypes.ThreadRename)) return;
            frames.Enqueue(frame);
            if (frame.Type == ConnectionMessageTypes.ThreadRename) renamed = true;
            if (frame.Type == ConnectionMessageTypes.GetTree)
            {
                var snapshot = wire.Tree(renamed ? "Wire name" : "Original", renamed ? 11 : 10);
                sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, target.DeviceId,
                    new TreeResponseBody { Revision = snapshot.Revision, SessionId = snapshot.SessionId, Snapshot = snapshot.Snapshot }, sessions.LocalDeviceId, frame.Id));
            }
        };
        var client = new CliPeerChatRename(new CliPeerTreeTransport(sessions, topology), TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(20));
        Assert.True((await client.RenameAsync(target, "Wire name", CancellationToken.None)).Changed);
        var rename = Assert.Single(frames, frame => frame.Type == ConnectionMessageTypes.ThreadRename);
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadRenameBody>(rename)!;
        Assert.Equal(wire.Project, body.ProjectId); Assert.Equal(wire.Thread, body.ThreadId); Assert.Equal("Wire name", body.NewName);
        Assert.All(frames, frame => Assert.Equal(target.DeviceId, frame.TargetDeviceId));
        Assert.All(frames.Where(frame => frame.Type == ConnectionMessageTypes.GetTree), frame => Assert.Equal(0, ConnectionMessageSerializer.DeserializeBody<GetTreeBody>(frame)!.IfRevisionGreaterThan));
        Assert.Empty(unexpectedCalls);
    }
    private sealed class Wire : ICliPeerTreeTransport
    {
        private EventHandler<TreeResponseEnvelope>? _received;
        public event EventHandler<TreeResponseEnvelope>? TreeReceived
        { add { _received += value; Subscribers++; } remove { _received -= value; Subscribers--; } }
        public string LocalDeviceId => "local-fixture";
        internal bool Online = true;
        internal int Subscribers;
        internal Action<int>? OnRequest;
        internal Action? OnRename;
        internal List<string> Requests = [];
        internal List<(string Device, string Project, string Thread, string Name)> Mutations = [];
        internal readonly string Project = Guid.NewGuid().ToString(), Thread = Guid.NewGuid().ToString();
        internal CliRemoteThreadTarget Target => new("peer-fixture", "Fixture", Project, Thread, "Original");
        internal TreeResponseEnvelope Tree(string name = "Original", long revision = 10, string session = "session-a", string? source = null) => new()
        {
            SourceDeviceId = source ?? Target.DeviceId, Revision = revision, SessionId = session,
            Snapshot = new() { Projects = [new() { Id = Project, Name = "Project", ThreadCount = 1 }],
                Threads = [new() { Id = Thread, ProjectId = Project, Name = name }] }
        };
        internal void Deliver(TreeResponseEnvelope response) => _received?.Invoke(this, response);
        public bool IsOnline(string deviceId) => Online && deviceId == Target.DeviceId;
        public void RequestFullTree(string deviceId) { Requests.Add(deviceId); OnRequest?.Invoke(Requests.Count); }
        public void Rename(string deviceId, string projectId, string threadId, string name) { Mutations.Add((deviceId, projectId, threadId, name)); OnRename?.Invoke(); }
        internal CliPeerChatRename Client(int timeout = 500) => new(this, TimeSpan.FromMilliseconds(timeout), TimeSpan.FromMilliseconds(5));
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("path")]
    [InlineData("windows")]
    public async Task Exact_peer_project_and_native_thread_are_used_and_only_a_newer_same_session_tree_confirms(string alias)
    {
        var wire = new Wire(); var target = wire.Target;
        if (alias != "guid") target = target with { AdvertisedId = $"projects/{wire.Project}/{wire.Thread}.json".Replace('/', alias == "windows" ? '\\' : '/') };
        TreeResponseEnvelope Response(string name, long revision, string? source = null)
        {
            var response = wire.Tree(name, revision, source: source); response.Snapshot.Threads[0].Id = target.AdvertisedId; return response;
        }
        wire.OnRequest = number =>
        {
            wire.Deliver(Response("Renamed", 99, "another-peer"));
            wire.Deliver(number switch { 1 => Response("Original", 10), 2 => Response("Renamed", 9), 3 => Response("Renamed", 10), _ => Response("Renamed", 11) });
        };
        var result = await wire.Client().RenameAsync(target, " Renamed ", CancellationToken.None);
        Assert.True(result.Changed); Assert.Equal("Renamed", result.Name);
        Assert.Equal((target.DeviceId, wire.Project, wire.Thread, "Renamed"), Assert.Single(wire.Mutations));
        Assert.All(wire.Requests, id => Assert.Equal(target.DeviceId, id)); Assert.Equal(4, wire.Requests.Count); Assert.Equal(0, wire.Subscribers);
    }

    [Fact]
    public async Task Matching_name_is_a_noop_and_missing_target_never_sends_a_mutation()
    {
        var wire = new Wire(); wire.OnRequest = _ => wire.Deliver(wire.Tree());
        Assert.False((await wire.Client().RenameAsync(wire.Target, "Original", CancellationToken.None)).Changed); Assert.Empty(wire.Mutations);
        wire.OnRequest = _ => { var tree = wire.Tree(); tree.Snapshot.Threads[0].Id = Guid.NewGuid().ToString(); wire.Deliver(tree); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => wire.Client().RenameAsync(wire.Target, "New", CancellationToken.None));
        Assert.Empty(wire.Mutations); Assert.Equal(0, wire.Subscribers);
    }

    [Theory]
    [InlineData("legacy-name")]
    [InlineData("../thread.json")]
    [InlineData("projects/wrong-owner/thread.json")]
    public async Task Unsupported_aliases_do_not_guess_names_or_send_any_request(string id)
    {
        var wire = new Wire(); await Assert.ThrowsAsync<ArgumentException>(() => wire.Client().RenameAsync(wire.Target with { AdvertisedId = id }, "New", CancellationToken.None));
        Assert.Empty(wire.Requests); Assert.Empty(wire.Mutations);
        var wrongProject = $"projects/{Guid.NewGuid()}/{wire.Thread}.json";
        await Assert.ThrowsAsync<ArgumentException>(() => wire.Client().RenameAsync(wire.Target with { AdvertisedId = wrongProject }, "New", CancellationToken.None));
    }

    [Fact]
    public async Task Offline_invalid_name_and_cancelled_preflight_do_not_send_mutations()
    {
        var wire = new Wire { Online = false };
        await Assert.ThrowsAsync<IOException>(() => wire.Client().RenameAsync(wire.Target, "New", CancellationToken.None)); Assert.Empty(wire.Requests);
        wire.Online = true;
        await Assert.ThrowsAsync<ArgumentException>(() => wire.Client().RenameAsync(wire.Target, "bad\nname", CancellationToken.None));
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.Client().RenameAsync(wire.Target, "New", stop.Token));
        Assert.Empty(wire.Mutations); Assert.Equal(0, wire.Subscribers);
    }

    [Fact]
    public async Task Preflight_timeout_is_distinct_from_unconfirmed_post_send_timeout_and_neither_retries_mutation()
    {
        var wire = new Wire(); var client = wire.Client(80);
        await Assert.ThrowsAsync<TimeoutException>(() => client.RenameAsync(wire.Target, "New", CancellationToken.None)); Assert.Empty(wire.Mutations);
        wire.OnRequest = _ => wire.Deliver(wire.Tree());
        await Assert.ThrowsAsync<CliPeerActionUncertainException>(() => client.RenameAsync(wire.Target, "New", CancellationToken.None));
        Assert.Single(wire.Mutations); Assert.Equal(0, wire.Subscribers);
        wire.Mutations.Clear(); wire.OnRequest = _ => wire.Deliver(wire.Tree(wire.Mutations.Count == 0 ? "Original" : "New", wire.Mutations.Count == 0 ? 10 : 11));
        Assert.True((await client.RenameAsync(wire.Target, "New", CancellationToken.None)).Changed); Assert.Single(wire.Mutations);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    [InlineData("restart")]
    [InlineData("send-error")]
    public async Task Post_send_failures_report_uncertain_delivery_and_release_subscriptions(string failure)
    {
        var wire = new Wire(); using var stop = new CancellationTokenSource();
        wire.OnRequest = number => wire.Deliver(wire.Tree(number == 1 ? "Original" : "New", number == 1 ? 10 : 11, number > 1 && failure == "restart" ? "session-b" : "session-a"));
        wire.OnRename = () =>
        {
            if (failure == "cancel") stop.Cancel();
            if (failure == "disconnect") wire.Online = false;
            if (failure == "send-error") throw new IOException("Fixture transport failure");
        };
        var error = await Assert.ThrowsAsync<CliPeerActionUncertainException>(() => wire.Client().RenameAsync(wire.Target, "New", stop.Token));
        Assert.Contains("may have completed", error.Message); Assert.Single(wire.Mutations); Assert.Equal(0, wire.Subscribers);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("duplicate")]
    [InlineData("revision")]
    public async Task Invalid_preflight_snapshots_are_rejected_without_a_rename(string invalid)
    {
        var wire = new Wire(); wire.OnRequest = _ =>
        {
            var tree = wire.Tree(session: invalid == "session" ? "" : "session-a", revision: invalid == "revision" ? -1 : 10);
            if (invalid == "duplicate") tree.Snapshot.Threads.Add(tree.Snapshot.Threads[0]); wire.Deliver(tree);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client().RenameAsync(wire.Target, "New", CancellationToken.None));
        Assert.Empty(wire.Mutations); Assert.Equal(0, wire.Subscribers);
    }

    [Fact]
    public async Task Incomplete_trees_and_unchanged_delta_responses_cannot_confirm_a_mutation()
    {
        var wire = new Wire(); wire.OnRequest = number =>
        {
            var tree = wire.Tree(number == 1 ? "Original" : "New", number == 1 ? 10 : 11);
            if (number > 1) tree.Snapshot.Projects[0].ThreadCount = 2; wire.Deliver(tree);
        };
        await Assert.ThrowsAsync<CliPeerActionUncertainException>(() => wire.Client(80).RenameAsync(wire.Target, "New", CancellationToken.None)); Assert.Single(wire.Mutations);
        wire.Mutations.Clear(); wire.Requests.Clear(); wire.OnRequest = number =>
        {
            if (number == 1) wire.Deliver(wire.Tree());
            else wire.Deliver(new() { SourceDeviceId = wire.Target.DeviceId, IsEmpty = true, Revision = 11, SessionId = "session-a" });
        };
        await Assert.ThrowsAsync<CliPeerActionUncertainException>(() => wire.Client(80).RenameAsync(wire.Target, "New", CancellationToken.None)); Assert.Single(wire.Mutations);
    }

    [Fact]
    public async Task Concurrent_rename_is_refused_and_cancelled_preflight_releases_the_busy_guard()
    {
        var wire = new Wire(); var client = wire.Client(); using var stop = new CancellationTokenSource();
        var pending = client.RenameAsync(wire.Target, "New", stop.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync(wire.Target, "Other", CancellationToken.None));
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); Assert.Equal(0, wire.Subscribers);
        wire.OnRequest = _ => wire.Deliver(wire.Tree()); Assert.False((await client.RenameAsync(wire.Target, "Original", CancellationToken.None)).Changed);
    }
}
