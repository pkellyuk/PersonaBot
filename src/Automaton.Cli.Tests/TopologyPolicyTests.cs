using System.Net;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class TopologyPolicyTests
{
    private static IServiceProvider Services(Automaton.Cli.Services.Application app) => (IServiceProvider)Field(app, "_serviceProvider")!;
    private static object? Field(object instance, string field) => instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);
    private static void Field(object instance, string field, object value) => instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ConnectedDeviceInfo Device(string id) => new() { DeviceId = id, DeviceName = id, Role = id == "relay" ? "master" : "slave", Capabilities = ["chat", "tree"] };
    private static ConnectionEnvelope Snapshot(params ConnectedDeviceInfo[] devices) => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TopologySnapshot, "relay", new TopologySnapshotBody { MasterDeviceId = "relay", Devices = devices.ToList() });
    private static ConnectionEnvelope Json(string body) { var envelope = Snapshot(); using var parsed = JsonDocument.Parse(body); envelope.Body = parsed.RootElement.Clone(); return envelope; }

    [Fact]
    public async Task Only_CLI_composition_selects_the_policy_and_existing_Core_constructor_keeps_legacy_behavior()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app);
        var policy = services.GetRequiredService<IConnectionTopologyPolicy>(); Assert.IsType<CliTopologyPolicy>(policy);
        Assert.Same(policy, Field(services.GetRequiredService<SlaveConnectionService>(), "_topologyPolicy"));
        Assert.Same(policy, Field(services.GetRequiredService<CliMasterServerService>(), "_topologyPolicy"));
        using var legacy = new SlaveConnectionService(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(), services.GetRequiredService<RemoteSessionService>());
        Assert.Null(Field(legacy, "_topologyPolicy"));
        Assert.Null(Field(legacy, "_clientPolicy"));
        Assert.Equal(new[] { "topology", "chat", "screen_view" }, (string[])Field(legacy, "_capabilities")!);
    }

    [Theory]
    [InlineData("null-devices")]
    [InlineData("null-device")]
    [InlineData("null-name")]
    [InlineData("null-capabilities")]
    [InlineData("missing-master")]
    [InlineData("wrong-master")]
    [InlineData("wrong-source")]
    [InlineData("duplicate-id")]
    [InlineData("long-id")]
    [InlineData("long-name")]
    [InlineData("capability-count")]
    [InlineData("long-capability")]
    [InlineData("control-name")]
    [InlineData("duplicate-property")]
    [InlineData("duplicate-case-property")]
    public void Invalid_snapshots_refuse_without_echoing_peer_payloads(string fault)
    {
        var value = Device("peer"); var envelope = Snapshot(Device("relay"), value);
        switch (fault)
        {
            case "null-devices": envelope = Json("{\"masterDeviceId\":\"relay\",\"devices\":null}"); break;
            case "null-device": envelope = Json("{\"masterDeviceId\":\"relay\",\"devices\":[null]}"); break;
            case "null-name": envelope = Json("{\"masterDeviceId\":\"relay\",\"devices\":[{\"deviceId\":\"relay\",\"deviceName\":null}]}"); break;
            case "null-capabilities": envelope = Json("{\"masterDeviceId\":\"relay\",\"devices\":[{\"deviceId\":\"relay\",\"capabilities\":null}]}"); break;
            case "missing-master": envelope = Snapshot(value); break;
            case "wrong-master": envelope = Json("{\"masterDeviceId\":\"other\",\"devices\":[]}"); break;
            case "wrong-source": envelope.SourceDeviceId = "other"; break;
            case "duplicate-id": value.DeviceId = "relay"; break;
            case "long-id": value.DeviceId = new('x', 129); break;
            case "long-name": value.DeviceName = "private-peer-payload" + new string('x', 4096); break;
            case "capability-count": value.Capabilities = Enumerable.Repeat("chat", 65).ToArray(); break;
            case "long-capability": value.Capabilities = [new('x', 129)]; break;
            case "control-name": value.DeviceName = "private-peer-payload\u001b[31m"; break;
            case "duplicate-property": envelope = Json("{\"masterDeviceId\":\"relay\",\"masterDeviceId\":\"other\",\"devices\":[]}"); break;
            case "duplicate-case-property": envelope = Json("{\"masterDeviceId\":\"relay\",\"MasterDeviceId\":\"other\",\"devices\":[]}"); break;
        }
        if (fault is "duplicate-id" or "long-id" or "long-name" or "capability-count" or "long-capability" or "control-name") envelope = Snapshot(Device("relay"), value);
        Assert.False(new CliTopologyPolicy().TryValidate(envelope, "relay", out var refusal));
        Assert.Contains("Topology update refused", refusal); Assert.DoesNotContain("private-peer-payload", refusal);
    }

    [Fact]
    public void Defaults_admit_master_plus_128_peers_and_guard_both_payload_and_retained_metadata()
    {
        var devices = Enumerable.Range(0, 128).Select(index => Device("peer-" + index)).Prepend(Device("relay")).ToArray();
        Assert.True(new CliTopologyPolicy().TryValidate(Snapshot(devices), "relay", out _));
        Assert.False(new CliTopologyPolicy().TryValidate(Snapshot(devices.Append(Device("overflow")).ToArray()), "relay", out _));
        var bounded = new CliTopologyPolicy(new(MetadataBytes: 2048));
        Assert.True(bounded.TryValidate(Snapshot(Device("relay"), Device("peer")), "relay", out _));
        var large = Device("peer"); large.DeviceName = new('x', 800);
        Assert.False(bounded.TryValidate(Snapshot(Device("relay"), large), "relay", out var metadata)); Assert.Contains("metadata", metadata);
        var payload = new CliTopologyPolicy(new(PayloadCharacters: 64));
        Assert.False(payload.TryValidate(Snapshot(Device("relay")), "relay", out var message)); Assert.Contains("payload", message);
        Assert.True(new CliTopologyPolicy().TryValidate(Json("{\"masterDeviceId\":\"relay\",\"devices\":[{\"deviceId\":\"relay\"}]}"), "relay", out _)); // Legacy optional fields.
    }

    [Fact]
    public void Excessive_device_count_is_checked_before_copying_the_payload_or_creating_DTOs()
    {
        var envelope = Json("{\"masterDeviceId\":\"relay\",\"devices\":[" + string.Join(',', Enumerable.Repeat("{}", 200_000)) + "]}");
        var policy = new CliTopologyPolicy(); policy.TryValidate(Snapshot(), "relay", out _);
        var before = GC.GetAllocatedBytesForCurrentThread(); Assert.False(policy.TryValidate(envelope, "relay", out var refusal)); var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("device count", refusal); Assert.True(allocated < 65536, $"Rejected topology allocated {allocated} bytes.");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Real_socket_updates_preserve_last_good_topology_and_callbacks_until_a_valid_repair(bool bounded, bool unrelatedError)
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app);
        await using var queue = new CliSocketSendQueue();
        var outgoing = Channel.CreateUnbounded<string>(); var closed = Signal();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build(); server.UseWebSockets();
        server.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            try
            {
                var hello = ConnectionMessageSerializer.DeserializeEnvelope(await Read(socket, context.RequestAborted))!;
                await Send(socket, ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.AuthChallenge, "relay", new AuthChallengeBody { Nonce = "fixture-nonce" }, replyTo: hello.Id), context.RequestAborted);
                var auth = ConnectionMessageSerializer.DeserializeEnvelope(await Read(socket, context.RequestAborted))!;
                var response = ConnectionMessageSerializer.DeserializeBody<AuthResponseBody>(auth)!;
                Assert.True(ConnectionAuthService.VerifySignature("fixture-key", "fixture-nonce", hello.SourceDeviceId, response.TimestampUtc, response.Signature));
                await Send(socket, ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RegisterAck, "relay", new RegisterAckBody { MasterDeviceId = "relay" }), context.RequestAborted);
                await foreach (var text in outgoing.Reader.ReadAllAsync(context.RequestAborted)) await Send(socket, text, context.RequestAborted);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            finally { closed.TrySetResult(); }
        });
        await server.StartAsync(); using var client = new ClientWebSocket(); await client.ConnectAsync(new Uri(server.Urls.Single().Replace("http:", "ws:")), default);
        var identity = services.GetRequiredService<DeviceIdentityService>(); var configs = services.GetRequiredService<ConnectionConfigService>();
        var status = services.GetRequiredService<ConnectionRuntimeStatusService>(); var topology = new DeviceTopologyService(); var sessions = services.GetRequiredService<RemoteSessionService>();
        using var slave = bounded ? new SlaveConnectionService(identity, configs, status, topology, sessions, null, null, queue, null, new CliTopologyPolicy(new(Devices: 2)))
            : new SlaveConnectionService(identity, configs, status, topology, sessions, null, null, queue);
        Field(slave, "_client", client);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var config = new ConnectionConfig { Auth = new() { SharedKey = "fixture-key" } };
        await ((Task)typeof(SlaveConnectionService).GetMethod("RegisterAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(slave, [client, identity.LoadOrCreate(), config, lifetime.Token])!).WaitAsync(lifetime.Token);
        status.Update(ConnectionMode.Slave, ConnectionRuntimeState.Connected, "Fixture connected.");
        var warnings = 0; status.StatusChanged += (_, _) => { if (status.Current.Message.StartsWith("Topology update refused")) warnings++; };
        var topologies = 0; var acknowledgements = new ConcurrentDictionary<string, TaskCompletionSource>();
        slave.EnvelopeReceived += (_, envelope) => { if (envelope.Type == ConnectionMessageTypes.TopologySnapshot) topologies++; if (acknowledgements.TryGetValue(envelope.Id, out var signal)) signal.TrySetResult(); };
        var receive = (Task)typeof(SlaveConnectionService).GetMethod("ReceiveLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(slave, [client, lifetime.Token])!;
        async Task Push(ConnectionEnvelope snapshot)
        {
            var barrier = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Pong, "relay", new { ok = true }); var signal = Signal(); Assert.True(acknowledgements.TryAdd(barrier.Id, signal));
            outgoing.Writer.TryWrite(ConnectionMessageSerializer.Serialize(snapshot)); outgoing.Writer.TryWrite(ConnectionMessageSerializer.Serialize(barrier)); await signal.Task.WaitAsync(lifetime.Token);
        }
        try
        {
            await Push(Snapshot(Device("relay"), Device("original"))); Assert.Contains(topology.Devices, device => device.DeviceId == "original");
            await Push(Snapshot(Device("relay"), Device("unexpected-a"), Device("unexpected-b")));
            await Push(Snapshot(Device("relay"), Device("unexpected-a"), Device("unexpected-b")));
            if (bounded) { Assert.Contains(topology.Devices, device => device.DeviceId == "original"); Assert.Equal(1, topologies); Assert.Equal(1, warnings); Assert.Contains("device count", status.Current.Message); }
            else { Assert.Equal(3, topology.Devices.Count); Assert.Equal(3, topologies); Assert.Equal(0, warnings); }
            if (unrelatedError) await Push(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Error, "relay", new ErrorBody { Message = "Unrelated relay error" }));
            await Push(Snapshot(Device("relay"), Device("repaired"))); Assert.Contains(topology.Devices, device => device.DeviceId == "repaired"); Assert.DoesNotContain(topology.Devices, device => device.DeviceId == "original");
            Assert.Equal(unrelatedError ? ConnectionRuntimeState.Error : ConnectionRuntimeState.Connected, status.Current.State); Assert.DoesNotContain("refused", status.Current.Message);
            if (unrelatedError) Assert.Equal("Unrelated relay error", status.Current.Message);
        }
        finally
        {
            outgoing.Writer.TryComplete(); lifetime.Cancel(); client.Abort();
            try { await receive.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData("capacity")]
    [InlineData("metadata")]
    [InlineData("invalid-hello")]
    [InlineData("replacement")]
    public async Task Master_registration_refuses_overflow_without_displacing_peers_and_allows_a_retired_identity_to_rejoin(string scenario)
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app); await using var queue = new CliSocketSendQueue();
        var policy = scenario == "metadata" ? new CliTopologyPolicy(new(MetadataBytes: 4096)) : new CliTopologyPolicy(new(Devices: 2));
        var identity = services.GetRequiredService<DeviceIdentityService>().LoadOrCreate(); var topology = services.GetRequiredService<DeviceTopologyService>();
        await using var master = new CliMasterServerService(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), topology,
            services.GetRequiredService<IMasterCertificateService>(), services.GetRequiredService<RemoteSessionService>(), sendQueue: queue, topologyPolicy: policy);
        using var existing = new QueueProbeSocket();
        var originalName = scenario == "metadata" ? new string('x', 800) : "Original peer";
        var type = typeof(CliMasterServerService).GetNestedType("AuthenticatedSocket", BindingFlags.NonPublic)!;
        var original = Activator.CreateInstance(type, ["existing", originalName, "fixture", existing, new[] { "chat", "tree" }])!;
        var connections = Field(master, "_connections")!; var item = connections.GetType().GetProperty("Item")!; item.SetValue(connections, original, ["existing"]);
        topology.UpdateTopology(identity.DeviceId, [new() { DeviceId = identity.DeviceId, DeviceName = identity.DeviceName, Role = "master" }, new() { DeviceId = "existing", DeviceName = originalName, Capabilities = ["chat", "tree"] }]);
        if (scenario == "replacement") existing.Abort();
        var configs = services.GetRequiredService<ConnectionConfigService>(); var previous = configs.LoadOrCreate(); var changed = configs.LoadOrCreate(); changed.Auth.SharedKey = "topology-registration-fixture"; configs.Save(changed);
        var source = scenario == "replacement" ? "existing" : "candidate"; var incoming = Channel.CreateUnbounded<string>(); var outcome = Signal();
        incoming.Writer.TryWrite(ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RegisterHello, source, new RegisterHelloBody
            { DeviceName = scenario == "invalid-hello" ? new('x', 4097) : scenario == "metadata" ? new('y', 800) : "Candidate", Platform = "fixture", Capabilities = ["chat", "tree"] }));
        var accepted = false; string? refusal = null;
        using var socket = new QueueProbeSocket((text, _, _) =>
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (envelope.Type == ConnectionMessageTypes.AuthChallenge)
            {
                var nonce = ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(envelope)!.Nonce; var timestamp = DateTime.UtcNow;
                incoming.Writer.TryWrite(ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.AuthResponse, source, new AuthResponseBody
                    { TimestampUtc = timestamp, Signature = ConnectionAuthService.ComputeSignature(changed.Auth.SharedKey, nonce, source, timestamp) }));
            }
            if (envelope.Type == ConnectionMessageTypes.RegisterAck) { accepted = true; outcome.TrySetResult(); }
            if (envelope.Type == ConnectionMessageTypes.Error) { refusal = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope)!.Message; outcome.TrySetResult(); }
            return Task.CompletedTask;
        }, async (buffer, token) =>
        {
            var text = await incoming.Reader.ReadAsync(token); if (text.Length == 0) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            var bytes = Encoding.UTF8.GetBytes(text); bytes.CopyTo(buffer.AsSpan()); return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        });
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handler = (Task)typeof(CliMasterServerService).GetMethod("HandleSocketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [socket, lifetime.Token])!;
        try
        {
            await outcome.Task.WaitAsync(lifetime.Token);
            if (scenario == "replacement")
            {
                Assert.True(accepted); Assert.NotSame(original, item.GetValue(connections, ["existing"]));
                await ((Task)typeof(CliMasterServerService).GetMethod("BroadcastTopologyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [lifetime.Token])!).WaitAsync(lifetime.Token);
                Assert.Contains(topology.Devices, device => device.DeviceId == "existing" && device.Capabilities.Contains("chat"));
            }
            else
            {
                Assert.False(accepted); Assert.NotNull(refusal); Assert.Same(original, item.GetValue(connections, ["existing"])); Assert.Equal(2, topology.Devices.Count);
                Assert.DoesNotContain(topology.Devices, device => device.DeviceId == "candidate");
                if (scenario == "invalid-hello") Assert.DoesNotContain(socket.Sent, sent => ConnectionMessageSerializer.DeserializeEnvelope(sent.Text)!.Type == ConnectionMessageTypes.AuthChallenge);
            }
        }
        finally
        {
            incoming.Writer.TryWrite(""); lifetime.Cancel(); await handler.WaitAsync(TimeSpan.FromSeconds(3)); configs.Save(previous);
        }
    }

    [Fact]
    public async Task Master_endpoint_bounds_pending_and_authenticated_socket_lifetimes_and_reclaims_capacity_after_cancellation()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = Services(app); await using var queue = new CliSocketSendQueue();
        await using var master = new CliMasterServerService(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(),
            services.GetRequiredService<IMasterCertificateService>(), services.GetRequiredService<RemoteSessionService>(), sendQueue: queue);
        var builder = new ApplicationBuilder(services); typeof(CliMasterServerService).GetMethod("ConfigureSocketEndpoint", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [builder]); var endpoint = builder.Build();
        using var all = new CancellationTokenSource(TimeSpan.FromSeconds(15)); using var first = CancellationTokenSource.CreateLinkedTokenSource(all.Token);
        var sockets = new List<QueueProbeSocket>(); var handlers = new List<Task>();
        (DefaultHttpContext Context, RequestSocketFeature Feature) Context(CancellationToken token)
        {
            var socket = new QueueProbeSocket(receive: async (_, cancellation) => { await Task.Delay(Timeout.Infinite, cancellation); throw new InvalidOperationException(); }); sockets.Add(socket);
            var feature = new RequestSocketFeature(socket); var context = new DefaultHttpContext { RequestServices = services, RequestAborted = token };
            context.Features.Set<IHttpWebSocketFeature>(feature); return (context, feature);
        }
        try
        {
            for (var index = 0; index < 144; index++) { var request = Context(index == 0 ? first.Token : all.Token); handlers.Add(endpoint(request.Context)); Assert.True(request.Feature.Accepted); }
            Assert.Equal(144, Field(master, "_activeSocketRequests"));
            var overflow = Context(all.Token); await endpoint(overflow.Context); Assert.Equal(503, overflow.Context.Response.StatusCode); Assert.False(overflow.Feature.Accepted);
            first.Cancel(); await handlers[0].WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(143, Field(master, "_activeSocketRequests"));
            var reused = Context(all.Token); handlers.Add(endpoint(reused.Context)); Assert.True(reused.Feature.Accepted); Assert.Equal(144, Field(master, "_activeSocketRequests"));
        }
        finally
        {
            all.Cancel(); await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(3)); foreach (var socket in sockets) socket.Dispose();
        }
        Assert.Equal(0, Field(master, "_activeSocketRequests"));
    }

    private sealed class RequestSocketFeature(WebSocket socket) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        internal bool Accepted { get; private set; }
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) { Accepted = true; return Task.FromResult(socket); }
    }

    private static Task Send(WebSocket socket, string text, CancellationToken token) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);
    private static async Task<string> Read(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[8192]; using var stream = new MemoryStream(); WebSocketReceiveResult result;
        do { result = await socket.ReceiveAsync(buffer, token); stream.Write(buffer, 0, result.Count); } while (!result.EndOfMessage);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
