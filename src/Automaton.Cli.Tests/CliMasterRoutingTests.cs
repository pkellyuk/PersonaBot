using System.Text.Json;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CliMasterRoutingTests
{
    [Fact]
    public async Task Required_protocol_messages_relay_to_the_selected_peer_without_local_execution()
    {
        var types = new[]
        {
            ConnectionMessageTypes.GetTree, ConnectionMessageTypes.TreeResponse,
            ConnectionMessageTypes.GetConversation, ConnectionMessageTypes.ConversationResponse,
            ConnectionMessageTypes.SessionInput, ConnectionMessageTypes.SessionEvent, ConnectionMessageTypes.SessionCancel,
            ConnectionMessageTypes.ProjectAdd, ConnectionMessageTypes.ProjectRemove, ConnectionMessageTypes.ProjectRename, ConnectionMessageTypes.ProjectClone,
            ConnectionMessageTypes.ThreadAdd, ConnectionMessageTypes.ThreadRemove, ConnectionMessageTypes.ThreadRename, ConnectionMessageTypes.ThreadClone,
            ConnectionMessageTypes.ThreadSetAutomation, ConnectionMessageTypes.ConversationCompact, ConnectionMessageTypes.ConversationStop,
            ConnectionMessageTypes.ConversationSetPermissionMode, ConnectionMessageTypes.GoalAdd, ConnectionMessageTypes.GoalUpdate,
            ConnectionMessageTypes.GoalDelete, ConnectionMessageTypes.GoalMove, ConnectionMessageTypes.GoalSnapshot,
            ConnectionMessageTypes.ProviderShare, ConnectionMessageTypes.ProviderShareResult, ConnectionMessageTypes.InboxAlert,
            ConnectionMessageTypes.RememberSearch, ConnectionMessageTypes.RememberSearchResponse,
            ConnectionMessageTypes.RememberGet, ConnectionMessageTypes.RememberGetResponse,
            ConnectionMessageTypes.ToolInvoke, ConnectionMessageTypes.ToolInvokeResponse
        };
        foreach (var type in types)
        {
            var harness = new Harness();
            var envelope = Message(type, "peer-a", "peer-b");
            envelope.SessionId = "session-1";
            using var lifetime = new CancellationTokenSource();

            await harness.Router.RouteAsync(envelope, "peer-a", lifetime.Token);

            var sent = Assert.Single(harness.Sent);
            Assert.Equal("peer-b", sent.Target);
            Assert.Equal(envelope.Id, sent.Envelope.Id);
            Assert.Equal(envelope.ReplyTo, sent.Envelope.ReplyTo);
            Assert.Equal(envelope.SourceDeviceId, sent.Envelope.SourceDeviceId);
            Assert.Equal(envelope.SessionId, sent.Envelope.SessionId);
            Assert.Equal(envelope.Body.GetRawText(), sent.Envelope.Body.GetRawText());
            Assert.Equal(lifetime.Token, sent.Token);
            Assert.Empty(harness.Local);
            Assert.Empty(harness.Broadcasts);
        }
    }

    [Fact]
    public async Task Targeted_master_messages_are_delivered_once_and_not_broadcast()
    {
        var harness = new Harness();
        var request = Message(ConnectionMessageTypes.GetConversation, "peer-a", "master");

        await harness.Router.RouteAsync(request, "peer-a", CancellationToken.None);

        Assert.Same(request, Assert.Single(harness.Local));
        Assert.Empty(harness.Sent);
        Assert.Empty(harness.Broadcasts);
    }

    [Fact]
    public async Task Inbox_broadcast_is_delivered_locally_and_excludes_its_incoming_connection()
    {
        var harness = new Harness();
        var alert = Message(ConnectionMessageTypes.InboxAlert, "peer-a", null);

        await harness.Router.RouteAsync(alert, "peer-a", CancellationToken.None);

        Assert.Same(alert, Assert.Single(harness.Local));
        var broadcast = Assert.Single(harness.Broadcasts);
        Assert.Same(alert, broadcast.Envelope);
        Assert.Equal("peer-a", broadcast.Excluded);
    }

    [Fact]
    public async Task Request_and_response_preserve_correlation_in_both_directions()
    {
        var harness = new Harness();
        var request = Message(ConnectionMessageTypes.GetConversation, "peer-a", "peer-b");
        var response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ConversationResponse, "peer-b",
            new { stateId = "chat-1", messages = new[] { "peer-owned transcript" } }, "peer-a", request.Id);

        await harness.Router.RouteAsync(request, "peer-a", CancellationToken.None);
        await harness.Router.RouteAsync(response, "peer-b", CancellationToken.None);

        Assert.Equal(new[] { "peer-b", "peer-a" }, harness.Sent.Select(item => item.Target));
        Assert.Equal(request.Id, harness.Sent[1].Envelope.ReplyTo);
        Assert.Empty(harness.Local);
    }

    [Fact]
    public async Task Unknown_messages_are_rejected_instead_of_blindly_relayed()
    {
        var harness = new Harness();
        var request = Message("future-unknown-operation", "peer-a", "peer-b");

        await harness.Router.RouteAsync(request, "peer-a", CancellationToken.None);

        var reply = Assert.Single(harness.Sent);
        Assert.Equal("peer-a", reply.Target);
        Assert.Equal(ConnectionMessageTypes.Error, reply.Envelope.Type);
        Assert.Equal(request.Id, reply.Envelope.ReplyTo);
        Assert.Empty(harness.Local);
    }

    [Fact]
    public async Task Missing_peer_returns_a_terminal_session_error_for_the_original_request()
    {
        var harness = new Harness { Available = target => target != "peer-b" };
        var request = Message(ConnectionMessageTypes.SessionInput, "peer-a", "peer-b");

        await harness.Router.RouteAsync(request, "peer-a", CancellationToken.None);

        var reply = Assert.Single(harness.Sent, item => item.Target == "peer-a");
        Assert.Equal(request.Id, reply.Envelope.ReplyTo);
        Assert.Equal("error", ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(reply.Envelope)!.Kind);
        Assert.Empty(harness.Local);
    }

    [Fact]
    public async Task Cancelled_routes_do_not_deliver_or_forward_any_message()
    {
        var harness = new Harness();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Router.RouteAsync(
            Message(ConnectionMessageTypes.SessionInput, "peer-a", "peer-b"), "peer-a", cancellation.Token));

        Assert.Empty(harness.Sent);
        Assert.Empty(harness.Local);
    }

    [Theory]
    [InlineData(ConnectionMessageTypes.DirectorAttach)]
    [InlineData(FileTransferMessageTypes.Offer)]
    public async Task Relay_capabilities_forward_to_peers_but_are_not_claimed_as_local_hosts(string type)
    {
        var harness = new Harness();
        var relay = Message(type, "peer-a", "peer-b");
        await harness.Router.RouteAsync(relay, "peer-a", CancellationToken.None);
        Assert.Equal("peer-b", Assert.Single(harness.Sent).Target);
        Assert.Empty(harness.Local);

        harness.Sent.Clear();
        var local = Message(type, "peer-a", "master");
        await harness.Router.RouteAsync(local, "peer-a", CancellationToken.None);

        var refusal = Assert.Single(harness.Sent);
        Assert.Equal("peer-a", refusal.Target);
        Assert.Equal(local.Id, refusal.Envelope.ReplyTo);
        Assert.Empty(harness.Local);
    }

    [Fact]
    public async Task Unavailable_peer_failure_completes_the_real_streaming_query_without_running_local_tools()
    {
        var identity = new DeviceIdentityService();
        var handler = new NoLocalCommands();
        var sessions = new RemoteSessionService(identity, handler);
        var router = new CliMasterMessageRouter(() => identity.LoadOrCreate().DeviceId, sessions.HandleInboundEnvelope,
            (_, _, _) => Task.FromResult(false), (_, _, _) => Task.CompletedTask);
        EventHandler<string> outbound = (_, json) => router.RouteAsync(ConnectionMessageSerializer.DeserializeEnvelope(json)!, null, CancellationToken.None).GetAwaiter().GetResult();
        sessions.OutboundMessageCreated += outbound;
        try
        {
            var result = await sessions.QueryStreamingAsync("missing-peer", "Missing peer",
                RemoteConversationRequestFactory.CreateStreamingSend("chat-1", "Chat", string.Empty, "hello"), onTextDelta: null, onStreamEvent: null)
                .WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(result.Success);
            Assert.Contains("not connected", result.Output);
            Assert.Equal(0, handler.Executions);
        }
        finally
        {
            sessions.OutboundMessageCreated -= outbound;
        }
    }

    [Fact]
    public async Task Whole_turn_cancellation_relays_session_cancel_to_the_original_peer()
    {
        var identity = new DeviceIdentityService();
        var handler = new NoLocalCommands();
        var sessions = new RemoteSessionService(identity, handler);
        var sent = new List<ConnectionEnvelope>();
        var started = new TaskCompletionSource<ConnectionEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new CliMasterMessageRouter(() => identity.LoadOrCreate().DeviceId, sessions.HandleInboundEnvelope,
            (_, envelope, _) =>
            {
                sent.Add(envelope);
                if (envelope.Type == ConnectionMessageTypes.SessionInput) started.TrySetResult(envelope);
                return Task.FromResult(true);
            }, (_, _, _) => Task.CompletedTask);
        EventHandler<string> outbound = (_, json) => router.RouteAsync(ConnectionMessageSerializer.DeserializeEnvelope(json)!, null, CancellationToken.None).GetAwaiter().GetResult();
        sessions.OutboundMessageCreated += outbound;
        using var chat = new ChatPage();
        using var shutdown = new CancellationTokenSource();
        var turns = new CliTurnCoordinator();
        try
        {
            var run = turns.RunAsync(chat, new ToolContext(), shutdown.Token, async token =>
                await sessions.QueryStreamingAsync("selected-peer", "Selected peer",
                    RemoteConversationRequestFactory.CreateStreamingSend("selected-chat", "Chat", string.Empty, "hello"),
                    onTextDelta: null, onStreamEvent: null, cancellationToken: token));
            var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            shutdown.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
            var cancel = Assert.Single(sent, envelope => envelope.Type == ConnectionMessageTypes.SessionCancel);
            Assert.Equal("selected-peer", cancel.TargetDeviceId);
            Assert.Equal(request.Id, cancel.ReplyTo);
            Assert.Equal(request.Id, ConnectionMessageSerializer.DeserializeBody<SessionCancelBody>(cancel)!.RequestId);
            Assert.Equal(0, handler.Executions);
        }
        finally
        {
            sessions.OutboundMessageCreated -= outbound;
        }
    }

    private static ConnectionEnvelope Message(string type, string source, string? target)
        => ConnectionMessageSerializer.CreateEnvelope(type, source, new { stateId = "chat-1", detail = "payload" }, target, "correlation-1");

    private sealed class Harness
    {
        public List<ConnectionEnvelope> Local { get; } = [];
        public List<(string Target, ConnectionEnvelope Envelope, CancellationToken Token)> Sent { get; } = [];
        public List<(ConnectionEnvelope Envelope, string? Excluded)> Broadcasts { get; } = [];
        public Func<string, bool> Available { get; init; } = _ => true;
        public CliMasterMessageRouter Router { get; }
        public Harness()
        {
            Router = new(() => "master", Local.Add, (target, envelope, token) =>
            {
                if (!Available(target)) return Task.FromResult(false);
                Sent.Add((target, ConnectionMessageSerializer.DeserializeEnvelope(ConnectionMessageSerializer.Serialize(envelope))!, token));
                return Task.FromResult(true);
            }, (envelope, excluded, _) => { Broadcasts.Add((envelope, excluded)); return Task.CompletedTask; });
        }
    }

    private sealed class NoLocalCommands : IRemoteCommandHandler
    {
        public int Executions;
        public string GetWelcomeText() => "Test peer";
        public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default)
        {
            Executions++;
            throw new InvalidOperationException("Remote queries must not execute local commands.");
        }
    }
}
