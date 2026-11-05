using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Automaton.AI.Providers;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class SocketQueueTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task Text(CliSocketSendQueue queue, QueueProbeSocket socket, string text, CancellationToken token = default) => queue.SendTextAsync(socket, text, null, token);
    private static Task Envelope(CliSocketSendQueue queue, QueueProbeSocket socket, ConnectionEnvelope envelope, CancellationToken token = default) => queue.SendTextAsync(socket, ConnectionMessageSerializer.Serialize(envelope), envelope, token);
    private static ConnectionEnvelope Request(string id, string source = "local", string target = "peer") => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, source, new SessionInputBody { Kind = "text", Text = "Do work" }, target, envelopeId: id);
    private static ConnectionEnvelope Cancel(string id, string source = "local", string target = "peer") => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, source, new SessionCancelBody { RequestId = id }, target, id);

    [Fact]
    public async Task One_socket_preserves_text_and_binary_order_without_concurrent_writes()
    {
        await using var queue = new CliSocketSendQueue(); using var socket = new QueueProbeSocket(async (_, _, token) => await Task.Delay(1, token));
        var tasks = Enumerable.Range(0, 100).Select(i => i % 2 == 0 ? Text(queue, socket, "text-" + i) : queue.SendBinaryAsync(socket, Encoding.UTF8.GetBytes("binary-" + i), default)).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, socket.PeakWriters); Assert.Equal(Enumerable.Range(0, 100).Select(i => (i % 2 == 0 ? "text-" : "binary-") + i), socket.Sent.Select(item => item.Text));
        Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task A_full_peer_fails_without_blocking_another_peer_and_disposal_waits_for_actual_write_cleanup()
    {
        var queue = new CliSocketSendQueue(new() { Frames = 2, Bytes = 32, GlobalBytes = 128 }); var entered = Signal(); var stopped = Signal(); var release = Signal();
        using var slow = new QueueProbeSocket(async (_, _, token) => { entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { stopped.TrySetResult(); await release.Task; } });
        using var healthy = new QueueProbeSocket();
        var first = Text(queue, slow, "one"); await entered.Task; var pending = Text(queue, slow, "two");
        await Text(queue, healthy, "healthy").WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => Text(queue, slow, "overflow"));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => pending); await stopped.Task;
        Assert.Equal(WebSocketState.Open, healthy.State);
        var dispose = queue.DisposeAsync().AsTask();
        try { Assert.False(dispose.IsCompleted); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<ConnectionTransportException>(() => first); await dispose.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task Global_and_UTF8_byte_limits_bound_payloads_across_sockets()
    {
        await using var queue = new CliSocketSendQueue(new() { Frames = 8, Bytes = 8, GlobalBytes = 8 }); var release = Signal();
        using var one = new QueueProbeSocket(async (_, _, token) => await release.Task.WaitAsync(token));
        using var two = new QueueProbeSocket(async (_, _, token) => await release.Task.WaitAsync(token)); using var three = new QueueProbeSocket();
        var first = Text(queue, one, "😀"); var second = Text(queue, two, "four");
        Assert.Equal(8, queue.Pending.Bytes);
        await Assert.ThrowsAsync<ConnectionTransportException>(() => Text(queue, three, "x"));
        Assert.Equal(WebSocketState.Open, one.State); Assert.Equal(WebSocketState.Open, two.State);
        release.SetResult(); await Task.WhenAll(first, second); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task Controls_have_reserved_capacity_and_priority_while_data_keeps_its_order()
    {
        await using var queue = new CliSocketSendQueue(new() { Frames = 2 }); var entered = Signal(); var release = Signal();
        using var socket = new QueueProbeSocket(async (text, _, token) => { if (text == "first") { entered.SetResult(); await release.Task.WaitAsync(token); } });
        var first = Text(queue, socket, "first"); await entered.Task; var second = Text(queue, socket, "second"); var control = Envelope(queue, socket, Cancel("not-dispatched"));
        Assert.Equal(1, queue.Pending.Controls); release.SetResult(); await Task.WhenAll(first, second, control);
        var sent = socket.Sent.Select(item => item.Text).ToArray(); Assert.Equal("first", sent[0]); Assert.Contains("session_cancel", sent[1]); Assert.Equal("second", sent[2]);
    }

    [Fact]
    public async Task A_cancel_withdraws_matching_unsent_requests_and_prevents_late_dispatch_without_affecting_other_sources()
    {
        await using var queue = new CliSocketSendQueue(); var entered = Signal(); var release = Signal();
        using var socket = new QueueProbeSocket(async (text, _, token) => { if (text == "held") { entered.SetResult(); await release.Task.WaitAsync(token); } });
        var held = Text(queue, socket, "held"); await entered.Task;
        var removed = Envelope(queue, socket, Request("request")); var other = Envelope(queue, socket, Request("request", "other-source"));
        var cancellation = Envelope(queue, socket, Cancel("request")); await Assert.ThrowsAsync<ConnectionRequestCancelledException>(() => removed);
        await Assert.ThrowsAsync<ConnectionRequestCancelledException>(() => Envelope(queue, socket, Request("request")));
        release.SetResult(); await Task.WhenAll(held, other, cancellation);
        var sent = socket.Sent.Where(item => item.Text.StartsWith('{')).Select(item => ConnectionMessageSerializer.DeserializeEnvelope(item.Text)!).ToArray();
        Assert.Equal(ConnectionMessageTypes.SessionCancel, sent[0].Type); Assert.Single(sent, item => item.Type == ConnectionMessageTypes.SessionInput && item.SourceDeviceId == "other-source");
        Assert.DoesNotContain(sent, item => item.Type == ConnectionMessageTypes.SessionInput && item.SourceDeviceId == "local");
    }

    [Fact]
    public async Task Caller_cancellation_withdraws_queued_data_but_allows_an_active_write_to_commit_before_the_cancel_control()
    {
        await using var queue = new CliSocketSendQueue(); var entered = Signal(); var release = Signal(); using var caller = new CancellationTokenSource();
        using var socket = new QueueProbeSocket(async (text, _, token) => { if (text == "active") { entered.SetResult(); await release.Task.WaitAsync(token); } });
        var active = Text(queue, socket, "active", caller.Token); await entered.Task; var queued = Text(queue, socket, "withdrawn", caller.Token); caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued); Assert.Equal(WebSocketState.Open, socket.State);
        var control = Envelope(queue, socket, Cancel("request")); release.SetResult(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active); await control;
        Assert.Equal(2, socket.Sent.Count); Assert.DoesNotContain(socket.Sent, item => item.Text == "withdrawn"); Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task A_stalled_send_deadline_fails_every_admitted_frame_and_releases_its_capacity()
    {
        await using var queue = new CliSocketSendQueue(new() { SendTimeout = TimeSpan.FromMilliseconds(100) });
        using var socket = new QueueProbeSocket(async (_, _, token) => await Task.Delay(Timeout.Infinite, token));
        var first = Text(queue, socket, "held"); var second = Text(queue, socket, "queued");
        await Assert.ThrowsAsync<ConnectionTransportException>(() => first.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => second); Assert.Equal(WebSocketState.Aborted, socket.State); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task A_cancel_control_deadline_aborts_a_stalled_data_write_instead_of_leaving_cancellation_queued_forever()
    {
        await using var queue = new CliSocketSendQueue(new() { CancellationGrace = TimeSpan.FromMilliseconds(100) }); var entered = Signal();
        using var socket = new QueueProbeSocket(async (_, _, token) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
        var held = Text(queue, socket, "held"); await entered.Task; var control = Envelope(queue, socket, Cancel("request"));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => control.WaitAsync(TimeSpan.FromSeconds(3))); await Assert.ThrowsAsync<ConnectionTransportException>(() => held);
        Assert.Equal(WebSocketState.Aborted, socket.State); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task Real_stream_decoding_waits_for_socket_capacity_and_preserves_a_buffered_burst()
    {
        await using var queue = new CliSocketSendQueue(new() { Frames = 8 }); await using var host = new CliHostedWork(default, queue);
        using var socket = new QueueProbeSocket(async (_, _, token) => await Task.Delay(1, token)); queue.BindPeer("peer", socket);
        var chunks = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid().ToString("N") + " ").ToArray();
        var stream = string.Join("", chunks.Select(chunk => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = chunk } } } }) + "\n\n")) + "data: [DONE]\n\n";
        using var client = new HttpClient(new StreamHandler(stream)); var provider = new LlamaCppHttpProvider(client, "http://127.0.0.1/v1", null);
        var sends = new List<Task>(); using var flow = OutboundFlowScope.Enter(host, "peer");
        var response = await provider.GenerateResponseAsync([], [], "fixture", textDeltaCallback: delta => sends.Add(Text(queue, socket, delta))).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(sends); Assert.Equal(string.Concat(chunks).TrimEnd(), response.Text); Assert.Equal(chunks, socket.Sent.Select(item => item.Text)); Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task A_connection_failure_cancels_its_owner_before_releasing_waiters_even_if_another_failure_callback_throws()
    {
        await using var queue = new CliSocketSendQueue(new() { Frames = 2 }); using var owner = new CancellationTokenSource(); var entered = Signal();
        queue.Failed += (_, _) => owner.Cancel(); queue.Failed += (_, _) => throw new IOException("failure callback fixture");
        using var socket = new QueueProbeSocket(async (_, _, token) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
        var held = Text(queue, socket, "held", owner.Token); await entered.Task; var queued = Text(queue, socket, "queued", owner.Token);
        await Assert.ThrowsAsync<ConnectionTransportException>(() => Text(queue, socket, "overflow"));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => queued); Assert.True(owner.IsCancellationRequested);
        await Assert.ThrowsAsync<ConnectionTransportException>(() => held); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    [Fact]
    public async Task Cancellation_history_is_bounded_and_is_released_with_its_connection_epoch()
    {
        await using var queue = new CliSocketSendQueue(); using var socket = new QueueProbeSocket();
        for (var i = 0; i < 1024; i++) await Envelope(queue, socket, Cancel("cancel-" + i));
        await Assert.ThrowsAsync<ConnectionTransportException>(() => Envelope(queue, socket, Cancel("overflow"))); Assert.Equal(WebSocketState.Aborted, socket.State);
        await queue.CloseAsync(socket); using var next = new QueueProbeSocket(); await Envelope(queue, next, Request("fresh-request")); Assert.Equal((0, 0L, 0), queue.Pending);
    }

    private sealed class StreamHandler(string data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") });
    }
}

internal sealed class QueueProbeSocket(Func<string, WebSocketMessageType, CancellationToken, Task>? send = null,
    Func<ArraySegment<byte>, CancellationToken, Task<WebSocketReceiveResult>>? receive = null) : WebSocket
{
    private WebSocketState _state = WebSocketState.Open;
    private int _writers;
    internal int PeakWriters;
    internal readonly ConcurrentQueue<(string Text, WebSocketMessageType Type)> Sent = new();
    public override WebSocketState State => _state;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override void Abort() => _state = WebSocketState.Aborted;
    public override void Dispose() => _state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token) { _state = WebSocketState.Closed; return Task.CompletedTask; }
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token) => CloseAsync(closeStatus, statusDescription, token);
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token) => receive?.Invoke(buffer, token) ?? throw new NotSupportedException();
    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
    {
        var writers = Interlocked.Increment(ref _writers); PeakWriters = Math.Max(PeakWriters, writers);
        try { var text = Encoding.UTF8.GetString(buffer); if (send != null) await send(text, type, token); Sent.Enqueue((text, type)); }
        finally { Interlocked.Decrement(ref _writers); }
    }
}
