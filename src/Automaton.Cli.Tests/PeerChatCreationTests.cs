using System.Text.Json;
using System.Collections.Concurrent;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class PeerChatCreationTests
{
    private sealed class NoLocalCommands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Remote creation must never invoke a local command.");
    }

    [Fact]
    public async Task Actual_session_adapter_uses_desktop_command_route_and_correlated_peer_response()
    {
        using var sessions = new RemoteSessionService(new DeviceIdentityService(), new NoLocalCommands(), null, null, null, null);
        var wire = new Wire(); var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new() { DeviceId = wire.Target.DeviceId, Status = "online" }]);
        var commands = new ConcurrentQueue<ConnectionEnvelope>(); var created = false;
        sessions.OutboundMessageCreated += (_, text) =>
        {
            var frame = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (frame.Type == ConnectionMessageTypes.GetTree)
            {
                Assert.Equal(wire.Target.DeviceId, frame.TargetDeviceId);
                var tree = wire.Tree(created);
                sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, wire.Target.DeviceId,
                    new TreeResponseBody { Revision = tree.Revision, SessionId = tree.SessionId, Snapshot = tree.Snapshot }, sessions.LocalDeviceId, frame.Id));
            }
            else if (frame.Type == ConnectionMessageTypes.SessionInput)
            {
                commands.Enqueue(frame); created = true;
                sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, wire.Target.DeviceId,
                    new SessionEventBody { Kind = "status", Chunk = wire.Reply().Output }, sessions.LocalDeviceId, frame.Id));
            }
        };
        var client = new CliPeerChatCreation(new CliPeerTreeTransport(sessions, topology), TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(10));
        Assert.Equal(wire.Thread, (await client.CreateAsync(wire.Target, CancellationToken.None)).AdvertisedId);
        var command = Assert.Single(commands); Assert.Equal(wire.Target.DeviceId, command.TargetDeviceId);
        var body = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(command)!;
        Assert.Equal(SessionInputBody.KindText, body.Kind); Assert.Equal($"thread new {wire.Project} --json", body.Text);
        Assert.Null(body.StateId);
    }

    private sealed class Wire : ICliPeerChatCreationTransport
    {
        private EventHandler<TreeResponseEnvelope>? _received;
        public event EventHandler<TreeResponseEnvelope>? TreeReceived
        { add { _received += value; Subscribers++; } remove { _received -= value; Subscribers--; } }
        public string LocalDeviceId => "local";
        internal readonly string Project = Guid.NewGuid().ToString(), Thread = Guid.NewGuid().ToString();
        internal const string Folder = "/peer/プロジェクト";
        internal CliRemoteProjectTarget Target => new("peer", "Fixture peer", Project, "Project");
        internal bool Online = true;
        internal int Subscribers, Requests, Creates;
        internal Action<int>? OnRequest;
        internal Func<CancellationToken, Task<RemoteCommandResult>>? OnCreate;
        public bool IsOnline(string id) => Online && id == Target.DeviceId;
        public void RequestFullTree(string id) { Assert.Equal(Target.DeviceId, id); OnRequest?.Invoke(++Requests); }
        public void Rename(string deviceId, string projectId, string threadId, string name) => throw new InvalidOperationException("Unexpected rename");
        public Task<RemoteCommandResult> CreateAsync(string id, string name, string project, CancellationToken token)
        {
            Assert.Equal(Target.DeviceId, id); Assert.Equal(Target.DeviceName, name); Assert.Equal(Project, project); Creates++;
            return OnCreate?.Invoke(token) ?? Task.FromResult(Reply());
        }
        internal RemoteCommandResult Reply() => new() { Success = true, Output = JsonSerializer.Serialize(new
            { Id = Thread, Name = "New chat 🍇", ProjectId = Project, ProjectPath = Folder, AutomationEnabled = false }) };
        internal TreeResponseEnvelope Tree(bool created = false, long? revision = null, string session = "session-a", string? source = null) => new()
        {
            SourceDeviceId = source ?? Target.DeviceId, SessionId = session, Revision = revision ?? (created ? 11 : 10),
            Snapshot = new() { Projects = [new() { Id = Project, Name = "Project", Path = Folder, ThreadCount = created ? 1 : 0 }],
                Threads = created ? [new() { Id = Thread, Name = "New chat 🍇", ProjectId = Project, ProjectPath = Folder }] : [] }
        };
        internal void Deliver(TreeResponseEnvelope value) => _received?.Invoke(this, value);
        internal CliPeerChatCreation Client(int timeout = 500) => new(this, TimeSpan.FromMilliseconds(timeout), TimeSpan.FromMilliseconds(5));
        internal void Normal() => OnRequest = _ => Deliver(Tree(Creates > 0));
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("path")]
    [InlineData("windows")]
    public async Task Creates_once_on_exact_peer_and_confirms_newer_same_session_tree_with_native_aliases(string alias)
    {
        var wire = new Wire();
        wire.OnRequest = n =>
        {
            wire.Deliver(wire.Tree(true, 99, source: "other-peer"));
            var tree = wire.Tree(n > 1, n <= 2 ? 10 : 11);
            if (n > 1 && alias != "guid") tree.Snapshot.Threads[0].Id = $"projects/{wire.Project}/{wire.Thread}.json".Replace('/', alias == "windows" ? '\\' : '/');
            wire.Deliver(tree);
        };
        var result = await wire.Client().CreateAsync(wire.Target, CancellationToken.None);
        Assert.Equal(wire.Target, result.Target); Assert.Equal("New chat 🍇", result.Name); Assert.Equal(Wire.Folder, result.WorkingDirectory);
        Assert.Equal(1, wire.Creates); Assert.Equal(3, wire.Requests); Assert.Equal(0, wire.Subscribers);
        Assert.Equal(wire.Thread, CliPeerChatRename.NativeThreadId(new("peer", "", wire.Project, result.AdvertisedId, result.Name)));
    }

    [Theory]
    [InlineData("self")]
    [InlineData("project-command")]
    [InlineData("project-name")]
    [InlineData("offline")]
    [InlineData("cancel")]
    [InlineData("missing-project")]
    [InlineData("missing-folder")]
    [InlineData("duplicate")]
    [InlineData("partial")]
    [InlineData("session")]
    public async Task Invalid_preflight_never_creates(string kind)
    {
        var wire = new Wire(); var target = wire.Target; using var stop = new CancellationTokenSource();
        if (kind == "self") target = target with { DeviceId = "local" };
        if (kind == "project-command") target = target with { ProjectId = wire.Project + " --other" };
        if (kind == "project-name") target = target with { ProjectId = "Project" };
        if (kind == "offline") wire.Online = false;
        if (kind == "cancel") stop.Cancel();
        wire.OnRequest = _ =>
        {
            var tree = wire.Tree();
            if (kind == "missing-project") tree.Snapshot.Projects.Clear();
            if (kind == "missing-folder") tree.Snapshot.Projects[0].Path = "";
            if (kind == "duplicate") tree.Snapshot.Projects.Add(tree.Snapshot.Projects[0]);
            if (kind == "partial") tree.Snapshot.Projects[0].ThreadCount = 1;
            if (kind == "session") tree = wire.Tree(session: "");
            wire.Deliver(tree);
        };
        await Assert.ThrowsAnyAsync<Exception>(() => wire.Client().CreateAsync(target, stop.Token));
        Assert.Equal(0, wire.Creates); Assert.Equal(0, wire.Subscribers);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    [InlineData("restart")]
    [InlineData("transport")]
    [InlineData("timeout")]
    [InlineData("failure")]
    [InlineData("malformed")]
    [InlineData("wrong-project")]
    [InlineData("wrong-folder")]
    [InlineData("automation")]
    [InlineData("duplicate-json")]
    [InlineData("oversize")]
    [InlineData("existing")]
    [InlineData("duplicate-alias")]
    [InlineData("tree-folder")]
    public async Task Uncertain_post_send_outcomes_never_retry_or_report_success(string kind)
    {
        var wire = new Wire(); using var stop = new CancellationTokenSource();
        wire.OnRequest = _ =>
        {
            var tree = wire.Tree(wire.Creates > 0 || kind == "existing", session: wire.Creates > 0 && kind == "restart" ? "session-b" : "session-a");
            if (wire.Creates > 0 && kind == "tree-folder") tree.Snapshot.Threads[0].ProjectPath = "/other";
            if (wire.Creates > 0 && kind == "duplicate-alias")
            {
                tree.Snapshot.Threads.Add(new() { Id = $"projects/{wire.Project}/{wire.Thread}.json", ProjectId = wire.Project, Name = "New chat 🍇", ProjectPath = Wire.Folder });
                tree.Snapshot.Projects[0].ThreadCount++;
            }
            wire.Deliver(tree);
        };
        wire.OnCreate = async token =>
        {
            if (kind == "cancel") stop.Cancel();
            if (kind == "disconnect") wire.Online = false;
            if (kind == "transport") throw new IOException("Fixture send failure");
            if (kind == "timeout") await Task.Delay(Timeout.Infinite, token);
            var reply = wire.Reply();
            return kind switch
            {
                "failure" => new() { Success = false, Output = "Unsupported command" },
                "malformed" => new() { Success = true, Output = "{}" },
                "wrong-project" => new() { Success = true, Output = reply.Output.Replace(wire.Project, Guid.NewGuid().ToString()) },
                "wrong-folder" => new() { Success = true, Output = reply.Output.Replace("ProjectPath", "OtherPath") },
                "automation" => new() { Success = true, Output = reply.Output.Replace("false", "true") },
                "duplicate-json" => new() { Success = true, Output = "{\"id\":\"duplicate\"," + reply.Output[1..] },
                "oversize" => new() { Success = true, Output = new string(' ', 65537) },
                _ => reply
            };
        };
        var error = await Assert.ThrowsAsync<CliPeerActionUncertainException>(() => wire.Client(150).CreateAsync(wire.Target, stop.Token));
        Assert.Contains("may have been created", error.Message); Assert.Equal(1, wire.Creates); Assert.Equal(0, wire.Subscribers);
    }

    [Fact]
    public async Task Preflight_timeout_and_concurrent_creation_release_the_gate_without_replaying()
    {
        var wire = new Wire(); var client = wire.Client(100);
        await Assert.ThrowsAsync<TimeoutException>(() => client.CreateAsync(wire.Target, CancellationToken.None)); Assert.Equal(0, wire.Creates);
        var waiting = client.CreateAsync(wire.Target, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateAsync(wire.Target, CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        wire.Normal(); Assert.NotNull(await client.CreateAsync(wire.Target, CancellationToken.None));
        Assert.Equal(1, wire.Creates); Assert.Equal(0, wire.Subscribers);
    }
}
