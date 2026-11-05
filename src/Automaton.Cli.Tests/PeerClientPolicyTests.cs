using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class PeerClientPolicyTests
{
    private static ConnectionEnvelope Envelope(string type, string source = "peer", string? target = "client") =>
        ConnectionMessageSerializer.CreateEnvelope(type, source, new { }, target);

    [Theory]
    [InlineData(ConnectionMessageTypes.GetTree)]
    [InlineData(ConnectionMessageTypes.SessionInput)]
    [InlineData(ConnectionMessageTypes.ToolInvoke)]
    [InlineData(ConnectionMessageTypes.GetConversation)]
    [InlineData(ConnectionMessageTypes.ProviderShare)]
    [InlineData(ConnectionMessageTypes.ConversationStop)]
    public void A_client_never_serves_incoming_requests_even_from_its_selected_peer(string type)
        => Assert.False(new CliPeerClientPolicy("peer", "client").AcceptIncoming(Envelope(type), "relay"));

    [Theory]
    [InlineData(ConnectionMessageTypes.TreeResponse)]
    [InlineData(ConnectionMessageTypes.ConversationResponse)]
    [InlineData(ConnectionMessageTypes.SessionEvent)]
    [InlineData(ConnectionMessageTypes.SessionOpened)]
    [InlineData(ConnectionMessageTypes.RememberGetResponse)]
    [InlineData(ConnectionMessageTypes.ToolInvokeResponse)]
    public void Peer_replies_require_the_selected_peer_and_this_client(string type)
    {
        var policy = new CliPeerClientPolicy("peer", "client");
        Assert.True(policy.AcceptIncoming(Envelope(type), "relay"));
        Assert.False(policy.AcceptIncoming(Envelope(type, "other"), "relay"));
        Assert.False(policy.AcceptIncoming(Envelope(type, target: "other-client"), "relay"));
        var newer = Envelope(type); newer.Version = 2; Assert.False(policy.AcceptIncoming(newer, "relay"));
    }

    [Theory]
    [InlineData(ConnectionMessageTypes.GetTree)]
    [InlineData(ConnectionMessageTypes.GetConversation)]
    [InlineData(ConnectionMessageTypes.SessionInput)]
    [InlineData(ConnectionMessageTypes.SessionCancel)]
    [InlineData(ConnectionMessageTypes.SessionEvent)]
    [InlineData(ConnectionMessageTypes.ThreadRename)]
    public void Outgoing_peer_requests_and_prompt_answers_are_bound_to_the_exact_destination(string type)
    {
        var policy = new CliPeerClientPolicy("peer", "client");
        Assert.True(policy.AcceptOutgoing(Envelope(type, "client", "peer"), "relay"));
        Assert.False(policy.AcceptOutgoing(Envelope(type, "client", "other"), "relay"));
        Assert.False(policy.AcceptOutgoing(Envelope(type, "client", null), "relay"));
        Assert.False(policy.AcceptOutgoing(Envelope(type, "spoof", "peer"), "relay"));
    }

    [Fact]
    public void Topology_is_master_bound_and_local_publications_and_binary_are_disabled()
    {
        var policy = new CliPeerClientPolicy("peer", "client");
        Assert.Equal(new[] { "topology" }, policy.Capabilities); Assert.False(policy.AllowBinaryFrames);
        Assert.True(policy.AcceptIncoming(Envelope(ConnectionMessageTypes.TopologySnapshot, "relay", null), "relay"));
        Assert.False(policy.AcceptIncoming(Envelope(ConnectionMessageTypes.TopologySnapshot), "relay"));
        Assert.False(policy.AcceptOutgoing(Envelope(ConnectionMessageTypes.TreeSnapshot, "client", null), "relay"));
        Assert.False(policy.AcceptOutgoing(Envelope(ConnectionMessageTypes.ConversationUpdated, "client", "peer"), "relay"));
    }

    [Fact]
    public async Task Refusing_one_unsent_query_does_not_cancel_other_work_to_the_same_peer()
    {
        using var sessions = new RemoteSessionService(new(), new Commands()); var sent = new List<ConnectionEnvelope>();
        sessions.OutboundMessageCreated += (_, text) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        var one = sessions.QueryStreamingAsync("peer", "Peer", RemoteConversationRequestFactory.CreateStreamingSend("one", "One", "", "Wait"), null, null, default);
        var two = sessions.QueryStreamingAsync("peer", "Peer", RemoteConversationRequestFactory.CreateStreamingSend("two", "Two", "", "Wait"), null, null, default);
        var request = sent.First(e => e.Type == ConnectionMessageTypes.SessionInput);
        var wrongPeer = ConnectionMessageSerializer.DeserializeEnvelope(ConnectionMessageSerializer.Serialize(request))!;
        wrongPeer.TargetDeviceId = "other"; sessions.NotifyRequestNotSent(wrongPeer); Assert.False(one.IsCompleted);
        sessions.NotifyRequestNotSent(request);
        var result = await one.WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(result.Success);
        Assert.Contains("no request was sent", result.Output); Assert.DoesNotContain("unknown outcome", result.Output);
        Assert.False(two.IsCompleted); sessions.NotifyTransportDisconnected(null, "fixture cleanup"); await two;
    }

    [Fact]
    public async Task Real_socket_advertises_a_nonserving_client_and_filters_before_callbacks_and_dispatch()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var relay = await DeviceRelayFixture.Start(async (_, socket, client, token) =>
        {
            await release.Task.WaitAsync(token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.SessionInput, "fixture-peer", client), token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.GetTree, "fixture-peer", client), token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.SessionEvent, "fixture-other", client), token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.SessionEvent, "fixture-peer", "other-client"), token);
            await socket.SendAsync(Encoding.UTF8.GetBytes("private-screen-frame").AsMemory(), WebSocketMessageType.Binary, true, token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.SessionEvent, "fixture-peer", client), token);
            await DeviceRelayFixture.Send(socket, Envelope(ConnectionMessageTypes.Pong, DeviceRelayFixture.RelayId, client), token);
        });
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var identity = services.GetRequiredService<DeviceIdentityService>(); var clientId = identity.LoadOrCreate().DeviceId;
        var commands = new Commands(); using var sessions = new RemoteSessionService(identity, commands);
        using var slave = new SlaveConnectionService(identity, services.GetRequiredService<ConnectionConfigService>(),
            new ConnectionRuntimeStatusService(), new DeviceTopologyService(), sessions) { HostsDirector = true };
        slave.ConfigureClientPolicy(new CliPeerClientPolicy("fixture-peer", clientId));
        using var socket = new ClientWebSocket(); socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true; // Synthetic loopback fixture only.
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15)); await socket.ConnectAsync(relay.Endpoint, lifetime.Token);
        typeof(SlaveConnectionService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(slave, socket);
        Task Invoke(string name, params object[] args) => (Task)typeof(SlaveConnectionService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(slave, args)!;
        await Invoke("RegisterAsync", socket, identity.LoadOrCreate(), new ConnectionConfig { Auth = new() { SharedKey = DeviceRelayFixture.Key } }, lifetime.Token);
        var hello = relay.Received.First(e => e.Type == ConnectionMessageTypes.RegisterHello);
        Assert.Equal(new[] { "topology" }, ConnectionMessageSerializer.DeserializeBody<RegisterHelloBody>(hello)!.Capabilities);
        var seen = new List<ConnectionEnvelope>(); var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var frames = 0;
        slave.EnvelopeReceived += (_, envelope) => { seen.Add(envelope); if (envelope.Type == ConnectionMessageTypes.Pong) barrier.TrySetResult(); };
        slave.ScreenFrameReceived += (_, _) => frames++;
        var receive = Invoke("ReceiveLoopAsync", socket, lifetime.Token); release.TrySetResult();
        try
        {
            await barrier.Task.WaitAsync(lifetime.Token);
            Assert.Equal(0, commands.Calls); Assert.Equal(0, frames);
            Assert.DoesNotContain(seen, e => e.Type is ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.GetTree);
            Assert.Single(seen, e => e.Type == ConnectionMessageTypes.SessionEvent);
            var refused = await sessions.InvokeRemoteToolAsync("fixture-other", "read", "{}", cancellationToken: lifetime.Token);
            Assert.Contains("no request was sent", refused.Error);
            Assert.DoesNotContain(relay.Received, e => e.Type == ConnectionMessageTypes.ToolInvoke);
            var broadcast = ConnectionMessageSerializer.Serialize(Envelope(ConnectionMessageTypes.TreeSnapshot, clientId, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke("SendAsync", socket, broadcast, lifetime.Token, null!));
        }
        finally
        {
            lifetime.Cancel(); socket.Abort();
            try { await receive.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
            await relay.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private sealed class Commands : IRemoteCommandHandler
    {
        internal int Calls;
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Calls); return Task.FromResult(new RemoteCommandResult { Success = true }); }
    }
}
