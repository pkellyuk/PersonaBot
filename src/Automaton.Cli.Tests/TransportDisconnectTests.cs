using System.Text;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class TransportDisconnectTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Losing_one_peer_completes_its_query_without_completing_another_peers_query()
    {
        using var sessions = new RemoteSessionService(new(), new Commands()); var sent = new List<ConnectionEnvelope>();
        sessions.OutboundMessageCreated += (_, text) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        var one = sessions.QueryStreamingAsync("peer-one", "One", RemoteConversationRequestFactory.CreateStreamingSend("state-one", "One", "", "Wait"), null, null, default);
        var two = sessions.QueryStreamingAsync("peer-two", "Two", RemoteConversationRequestFactory.CreateStreamingSend("state-two", "Two", "", "Wait"), null, null, default);
        sessions.NotifyTransportDisconnected("peer-one", "queue overflow");
        var failed = await one.WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(failed.Success); Assert.Contains("unknown outcome", failed.Output); Assert.False(two.IsCompleted);
        sessions.NotifyTransportDisconnected(null, "relay lost"); Assert.False((await two.WaitAsync(TimeSpan.FromSeconds(2))).Success);
        Assert.Equal(2, sent.Count(item => item.Type == ConnectionMessageTypes.SessionInput));
    }

    [Theory]
    [InlineData(ConnectionMessageTypes.SessionInput)]
    [InlineData(ConnectionMessageTypes.ToolInvoke)]
    public async Task Already_cancelled_RPC_calls_never_emit_a_request(string type)
    {
        using var sessions = new RemoteSessionService(new(), new Commands()); var sent = new List<ConnectionEnvelope>(); sessions.OutboundMessageCreated += (_, text) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        if (type == ConnectionMessageTypes.SessionInput)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sessions.QueryStreamingAsync("peer", "Peer", RemoteConversationRequestFactory.CreateStreamingSend("state", "Chat", "", "Wait"), onTextDelta: null, onStreamEvent: null, cancellationToken: stop.Token));
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sessions.InvokeRemoteToolAsync("peer", "read", "{}", cancellationToken: stop.Token));
        Assert.DoesNotContain(sent, item => item.Type == type);
    }

    [Fact]
    public async Task A_failing_cancellation_sender_cannot_leave_the_local_streaming_query_pending()
    {
        using var sessions = new RemoteSessionService(new(), new Commands());
        sessions.OutboundMessageCreated += (_, text) => { if (ConnectionMessageSerializer.DeserializeEnvelope(text)!.Type == ConnectionMessageTypes.SessionCancel) throw new IOException("sender fixture"); };
        using var stop = new CancellationTokenSource(); var query = sessions.QueryStreamingAsync("peer", "Peer", RemoteConversationRequestFactory.CreateStreamingSend("state", "Chat", "", "Wait"), onTextDelta: null, onStreamEvent: null, cancellationToken: stop.Token);
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Tool_RPC_replies_are_peer_bound_and_transport_loss_finishes_the_wait_without_replay()
    {
        var identity = new DeviceIdentityService(); using var sessions = new RemoteSessionService(identity, new Commands()); ConnectionEnvelope? sent = null;
        sessions.OutboundMessageCreated += (_, text) => { var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!; if (envelope.Type == ConnectionMessageTypes.ToolInvoke) sent = envelope; };
        var query = sessions.InvokeRemoteToolAsync("peer", "read", "{}"); Assert.NotNull(sent);
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ToolInvokeResponse, "other-peer", new ToolInvokeResponseBody { ResultJson = "unexpected" }, identity.LoadOrCreate().DeviceId, sent.Id));
        Assert.False(query.IsCompleted); sessions.NotifyTransportDisconnected("peer", "connection dropped");
        var result = await query.WaitAsync(TimeSpan.FromSeconds(2)); Assert.Contains("not replayed", result.Error); Assert.Null(result.ResultJson);
    }

    [Fact]
    public async Task Cancellation_of_nonstreaming_incoming_work_is_bound_to_its_source_peer()
    {
        var entered = Signal(); var cancelled = Signal(); var identity = new DeviceIdentityService(); var done = Signal();
        using var sessions = new RemoteSessionService(identity, new Commands(async token => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled.SetResult(); } }));
        var input = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "owner-peer", new SessionInputBody { Kind = "text", Text = "wait" }, identity.LoadOrCreate().DeviceId);
        sessions.OutboundMessageCreated += (_, text) => { var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!; if (envelope.ReplyTo == input.Id && envelope.Type == ConnectionMessageTypes.SessionEvent) done.TrySetResult(); };
        sessions.HandleInboundEnvelope(input); await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "other-peer", new SessionCancelBody { RequestId = input.Id }, identity.LoadOrCreate().DeviceId));
        Assert.False(cancelled.Task.IsCompleted);
        sessions.NotifyTransportDisconnected("owner-peer", "connection lost"); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)); await done.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Raw_replay_waits_for_capacity_and_emits_all_lines_before_its_terminal_result()
    {
        await using var queue = new CliSocketSendQueue(new() { Frames = 8 }); await using var work = new CliHostedWork(default, queue);
        using var socket = new QueueProbeSocket(async (_, _, token) => await Task.Delay(1, token)); queue.BindPeer("requester", socket);
        var state = "raw-flow-" + Guid.NewGuid().ToString("N"); Assert.True(await new ConversationPersistenceService(state).SaveStateAsync(new() { Directory = CliTestEnvironment.HomeDirectory }));
        var identity = new DeviceIdentityService(); using var sessions = new RemoteSessionService(identity, new Commands(), new ReplayRunner(), null, null, work);
        var input = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "requester", new SessionInputBody { Kind = SessionInputBody.KindConversationSendStreaming, StateId = state, UserMessage = "Replay fixture", FallbackWorkingDirectory = CliTestEnvironment.HomeDirectory }, identity.LoadOrCreate().DeviceId);
        var sent = new List<Task>();
        sessions.OutboundMessageCreated += (_, text) =>
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (envelope.TargetDeviceId == "requester" && envelope.ReplyTo == input.Id)
                lock (sent) sent.Add(queue.SendTextAsync(socket, text, envelope, default));
        };
        sessions.HandleInboundEnvelope(input);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (socket.Sent.Count < 201 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Task[] pending; lock (sent) pending = sent.ToArray(); await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3));
        var messages = socket.Sent.Select(item => ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!)!).ToArray();
        Assert.Equal(201, messages.Length); Assert.All(messages.Take(200), item => Assert.Equal("raw", item.Stream)); Assert.Equal("status", messages[^1].Kind);
        Assert.Equal(Enumerable.Range(1, 200), messages.Take(200).Select(item => item.TextSeq)); Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket.State);
    }

    private sealed class Commands(Func<CancellationToken, Task>? run = null) : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public async Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
        { if (run != null) await run(cancellationToken); return new() { Success = true, Output = "Done" }; }
    }
    private sealed class ReplayRunner : IRemoteConversationService
    {
        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < 200; i++) rawStreamRecorder!.RecordLine("data: " + JsonSerializer.Serialize(new { value = i }));
            return Task.FromResult(new RemoteConversationTranscript { StateId = stateId, Directory = fallbackWorkingDirectory });
        }
        public void ClearConversation(string stateId) { }
    }
}
