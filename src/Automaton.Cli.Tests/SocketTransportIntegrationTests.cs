using System.Collections;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class SocketTransportIntegrationTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static IServiceProvider Services(Automaton.Cli.Services.Application app) => (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
    private static CliMasterServerService Master(IServiceProvider services, CliSocketSendQueue queue) => new(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(), services.GetRequiredService<IMasterCertificateService>(), services.GetRequiredService<RemoteSessionService>(), sendQueue: queue);
    private static object Add(CliMasterServerService master, string peer, WebSocket socket)
    {
        var type = typeof(CliMasterServerService).GetNestedType("AuthenticatedSocket", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, [peer, peer, "fixture", socket, Array.Empty<string>()])!;
        var dictionary = typeof(CliMasterServerService).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(master)!;
        dictionary.GetType().GetProperty("Item")!.SetValue(dictionary, connection, [peer]);
        return connection;
    }
    private static CliTreeSnapshotCache Cache(CliMasterServerService master) => (CliTreeSnapshotCache)typeof(CliMasterServerService).GetField("_treeSnapshots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(master)!;
    private static Task Replay(CliMasterServerService master, string peer, CancellationToken token = default) => (Task)typeof(CliMasterServerService).GetMethod("ReplayCachedTreeSnapshotsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [peer, token])!;
    private static Task RouteSnapshot(CliMasterServerService master, ConnectionEnvelope envelope, string peer, object connection) => (Task)typeof(CliMasterServerService).GetMethod("RouteWithSnapshotCacheAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [envelope, peer, connection, CancellationToken.None])!;
    private static ConnectionEnvelope Snapshot(string peer, long sequence) => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeSnapshot, peer, new TreeSnapshotBody { Sequence = sequence });

    [Fact]
    public async Task A_missing_hint_requests_a_full_tree_addressed_to_the_joining_client()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        using var owner = new QueueProbeSocket(); using var joining = new QueueProbeSocket(); Add(master, "owner", owner); Add(master, "joining", joining);
        await Replay(master, "joining");
        var request = ConnectionMessageSerializer.DeserializeEnvelope(Assert.Single(owner.Sent).Text)!;
        Assert.Equal(ConnectionMessageTypes.GetTree, request.Type); Assert.Equal("joining", request.SourceDeviceId); Assert.Equal("owner", request.TargetDeviceId);
        Assert.Equal(0, ConnectionMessageSerializer.DeserializeBody<GetTreeBody>(request)!.IfRevisionGreaterThan);
        // A full response uses the normal router and reaches the joining socket.
        var router = (CliMasterMessageRouter)typeof(CliMasterServerService).GetField("_router", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(master)!;
        await router.RouteAsync(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, "owner", new TreeResponseBody { Revision = 42 }, "joining", request.Id), "owner", default);
        Assert.Contains(joining.Sent, item => ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!.ReplyTo == request.Id);
        Assert.Equal((0, 0L, 0), Cache(master).Usage);
    }

    [Fact]
    public async Task Exhausting_replay_reader_admission_uses_a_full_refresh_instead_of_an_old_hint()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        using var owner = new QueueProbeSocket(); using var joining = new QueueProbeSocket(); Add(master, "owner", owner); Add(master, "joining", joining);
        var cache = Cache(master); cache.Store(Snapshot("owner", 1));
        var readers = Enumerable.Range(0, 128).Select(_ => cache.Acquire("owner")!).ToArray();
        try
        {
            await Replay(master, "joining");
            Assert.Equal(ConnectionMessageTypes.GetTree, ConnectionMessageSerializer.DeserializeEnvelope(Assert.Single(owner.Sent).Text)!.Type);
            Assert.DoesNotContain(joining.Sent, item => ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!.Type == ConnectionMessageTypes.TreeSnapshot);
            Assert.Equal(128, cache.Usage.Readers);
        }
        finally { foreach (var reader in readers) reader.Dispose(); }
        Assert.Equal(0, cache.Usage.Readers);
    }

    [Fact]
    public async Task A_pinned_cached_replay_precedes_a_newer_live_snapshot_on_the_same_socket()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        var entered = Signal(); var release = Signal();
        using var owner = new QueueProbeSocket(); using var joining = new QueueProbeSocket(async (text, _, token) =>
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (envelope.Type == ConnectionMessageTypes.TreeSnapshot && ConnectionMessageSerializer.DeserializeBody<TreeSnapshotBody>(envelope)!.Sequence == 1)
            { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        });
        var source = Add(master, "owner", owner); Add(master, "joining", joining); var cache = Cache(master); cache.Store(Snapshot("owner", 1));
        var replay = Replay(master, "joining"); Task? live = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(1, cache.Usage.Readers);
            live = RouteSnapshot(master, Snapshot("owner", 2), "owner", source); Assert.False(live.IsCompleted);
            Assert.Equal(1, cache.Usage.Readers); Assert.Equal(1, cache.Usage.Peers);
        }
        finally { release.TrySetResult(); await replay.WaitAsync(TimeSpan.FromSeconds(3)); if (live != null) await live.WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.Equal(new long[] { 1, 2 }, joining.Sent.Select(item => ConnectionMessageSerializer.DeserializeBody<TreeSnapshotBody>(ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!)!.Sequence));
        Assert.Equal(0, cache.Usage.Readers); using var latest = cache.Acquire("owner"); Assert.Equal(2, ConnectionMessageSerializer.DeserializeBody<TreeSnapshotBody>(ConnectionMessageSerializer.DeserializeEnvelope(latest!.Text)!)!.Sequence);
    }

    [Fact]
    public async Task Out_of_order_pushes_do_not_replace_a_newer_hint_even_after_cache_eviction()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        using var owner = new QueueProbeSocket(); using var joining = new QueueProbeSocket(); var source = Add(master, "owner", owner); Add(master, "joining", joining);
        await RouteSnapshot(master, Snapshot("owner", 3), "owner", source); Cache(master).Clear();
        await RouteSnapshot(master, Snapshot("owner", 2), "owner", source);
        Assert.Single(joining.Sent); Assert.False(Cache(master).Contains("owner"));
        await Replay(master, "joining"); Assert.Equal(ConnectionMessageTypes.GetTree, ConnectionMessageSerializer.DeserializeEnvelope(Assert.Single(owner.Sent).Text)!.Type);
    }

    [Fact]
    public async Task A_retired_socket_cannot_cache_or_broadcast_for_its_replacement()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        using var retired = new QueueProbeSocket(); using var replacement = new QueueProbeSocket(); using var joining = new QueueProbeSocket();
        var old = Add(master, "owner", retired); var current = Add(master, "owner", replacement); Add(master, "joining", joining);
        await RouteSnapshot(master, Snapshot("owner", 900), "owner", old); Assert.False(Cache(master).Contains("owner")); Assert.Empty(joining.Sent);
        await RouteSnapshot(master, Snapshot("owner", 1), "owner", current); Assert.True(Cache(master).Contains("owner")); Assert.Single(joining.Sent);
        await RouteSnapshot(master, Snapshot("claimed-owner", 2), "owner", current); Assert.False(Cache(master).Contains("claimed-owner")); Assert.Single(joining.Sent);
    }

    [Fact]
    public async Task Authenticated_registration_invalidates_the_previous_process_hint_and_accepts_its_reset_sequence()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app);
        await using var queue = new CliSocketSendQueue(); await using var master = Master(services, queue);
        var configs = services.GetRequiredService<ConnectionConfigService>(); var config = configs.LoadOrCreate(); var previousKey = config.Auth.SharedKey;
        config.Auth.SharedKey = "snapshot-registration-fixture"; configs.Save(config);
        using var retired = new QueueProbeSocket(); var old = Add(master, "owner", retired); Cache(master).Store(Snapshot("owner", 900)); retired.Abort();
        var registered = Signal(); var pushed = Signal(); var incoming = Channel.CreateUnbounded<string>(new() { SingleReader = true });
        using var joining = new QueueProbeSocket((text, _, _) =>
        {
            if (ConnectionMessageSerializer.DeserializeEnvelope(text)?.Type == ConnectionMessageTypes.TreeSnapshot) pushed.TrySetResult();
            return Task.CompletedTask;
        });
        Add(master, "joining", joining);
        incoming.Writer.TryWrite(ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RegisterHello, "owner", new RegisterHelloBody { DeviceName = "owner", Platform = "fixture" }));
        using var socket = new QueueProbeSocket((text, _, _) =>
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (envelope.Type == ConnectionMessageTypes.AuthChallenge)
            {
                var timestamp = DateTime.UtcNow; var nonce = ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(envelope)!.Nonce;
                incoming.Writer.TryWrite(ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.AuthResponse, "owner", new AuthResponseBody
                { TimestampUtc = timestamp, Signature = ConnectionAuthService.ComputeSignature(config.Auth.SharedKey, nonce, "owner", timestamp) }));
            }
            if (envelope.Type == ConnectionMessageTypes.RegisterAck) registered.TrySetResult();
            return Task.CompletedTask;
        }, async (buffer, token) =>
        {
            var text = await incoming.Reader.ReadAsync(token);
            if (text.Length == 0) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            var bytes = Encoding.UTF8.GetBytes(text); bytes.CopyTo(buffer.AsSpan()); return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        });
        using var lifetime = new CancellationTokenSource();
        var handler = (Task)typeof(CliMasterServerService).GetMethod("HandleSocketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [socket, lifetime.Token])!;
        try
        {
            await registered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(Cache(master).Contains("owner"));
            incoming.Writer.TryWrite(ConnectionMessageSerializer.Serialize(Snapshot("owner", 1)));
            await pushed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var hint = Cache(master).Acquire("owner"); Assert.Equal(1, ConnectionMessageSerializer.DeserializeBody<TreeSnapshotBody>(ConnectionMessageSerializer.DeserializeEnvelope(hint!.Text)!)!.Sequence);
            await RouteSnapshot(master, Snapshot("owner", 1000), "owner", old);
            Assert.Single(joining.Sent, item => ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!.Type == ConnectionMessageTypes.TreeSnapshot);
        }
        finally
        {
            try { incoming.Writer.TryWrite(""); lifetime.Cancel(); await handler.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { config.Auth.SharedKey = previousKey; configs.Save(config); }
        }
        Assert.False(Cache(master).Contains("owner"));
    }

    [Fact]
    public async Task Cancelling_a_slow_replay_releases_its_reader_without_dropping_the_cached_hint()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        var entered = Signal(); var release = Signal(); using var cancellation = new CancellationTokenSource();
        using var owner = new QueueProbeSocket(); using var joining = new QueueProbeSocket(async (_, _, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); });
        Add(master, "owner", owner); Add(master, "joining", joining); Cache(master).Store(Snapshot("owner", 1));
        var replay = Replay(master, "joining", cancellation.Token);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(1, Cache(master).Usage.Readers); cancellation.Cancel(); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, Cache(master).Usage.Readers); Assert.True(Cache(master).Contains("owner"));
        await master.StopAsync(); Assert.Equal((0, 0L, 0), Cache(master).Usage);
    }

    [Fact]
    public async Task A_slow_first_broadcast_recipient_does_not_delay_delivery_to_the_other_recipient()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(); await using var master = Master(Services(app), queue);
        string? first = null; var slowEntered = Signal(); var healthySent = Signal(); var release = Signal();
        async Task Send(string peer, CancellationToken token) { if (peer == first) { slowEntered.TrySetResult(); await release.Task.WaitAsync(token); } else healthySent.TrySetResult(); }
        using var one = new QueueProbeSocket((_, _, token) => Send("one", token)); using var two = new QueueProbeSocket((_, _, token) => Send("two", token)); Add(master, "one", one); Add(master, "two", two);
        var dictionary = (IEnumerable)typeof(CliMasterServerService).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(master)!;
        var pair = dictionary.Cast<object>().First(); first = (string)pair.GetType().GetProperty("Key")!.GetValue(pair)!;
        var broadcast = (Task)typeof(CliMasterServerService).GetMethod("BroadcastEnvelopeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "master", new SessionEventBody { Kind = "output", Stream = "text", Chunk = "frame" }), null, CancellationToken.None])!;
        try { await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)); await healthySent.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(broadcast.IsCompleted); }
        finally { release.TrySetResult(); await broadcast.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Theory]
    [InlineData(WebSocketMessageType.Text)]
    [InlineData(WebSocketMessageType.Binary)]
    public async Task Master_receive_limits_apply_to_the_total_of_fragmented_messages(WebSocketMessageType type)
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); await using var queue = new CliSocketSendQueue(new() { Bytes = 8 }); await using var master = Master(Services(app), queue);
        var reads = 0; using var socket = new QueueProbeSocket(receive: (buffer, _) =>
        {
            reads++; Encoding.UTF8.GetBytes("four").AsSpan().CopyTo(buffer.AsSpan()); return Task.FromResult(new WebSocketReceiveResult(4, type, reads == 4));
        });
        var read = (Task)typeof(CliMasterServerService).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [socket, CancellationToken.None, null])!;
        await Assert.ThrowsAsync<Automaton.Core.Interfaces.ConnectionTransportException>(() => read); Assert.Equal(3, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slave_receive_limits_are_opt_in_and_preserve_the_existing_unscoped_constructor(bool bounded)
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app); await using var queue = new CliSocketSendQueue(new() { Bytes = 64 });
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0)); await using var server = builder.Build(); server.UseWebSockets(); var release = Signal();
        var json = ConnectionMessageSerializer.Serialize(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, "peer", new { value = new string('x', 128) })); var bytes = Encoding.UTF8.GetBytes(json);
        server.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            try
            {
                for (var offset = 0; offset < bytes.Length; offset += 32)
                    await socket.SendAsync(bytes.AsMemory(offset, Math.Min(32, bytes.Length - offset)), WebSocketMessageType.Text, offset + 32 >= bytes.Length, context.RequestAborted);
                await release.Task.WaitAsync(context.RequestAborted);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        });
        await server.StartAsync(); using var client = new ClientWebSocket(); await client.ConnectAsync(new Uri(server.Urls.Single().Replace("http:", "ws:")), default);
        using var slave = new SlaveConnectionService(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(), services.GetRequiredService<RemoteSessionService>(), null, null, bounded ? queue : null);
        try
        {
            var read = (Task)typeof(SlaveConnectionService).GetMethod("ReceiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(slave, [client, CancellationToken.None])!;
            if (bounded) await Assert.ThrowsAsync<Automaton.Core.Interfaces.ConnectionTransportException>(() => read.WaitAsync(TimeSpan.FromSeconds(3)));
            else await read.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { release.TrySetResult(); client.Abort(); }
    }

    [Fact]
    public async Task Repeated_connections_release_writer_state_and_capacity_instead_of_accumulating_across_reconnects()
    {
        await using var queue = new CliSocketSendQueue();
        for (var i = 0; i < 256; i++)
        {
            using var socket = new QueueProbeSocket(); queue.BindPeer("reconnecting-peer", socket);
            await queue.SendTextAsync(socket, "frame", null, default); await queue.CloseAsync(socket); Assert.Equal((0, 0L, 0), queue.Pending);
        }
    }
}
