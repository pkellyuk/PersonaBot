using System.Net.WebSockets;
using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliSocketQueueLimits
{
    internal int Frames { get; init; } = 1024;
    internal long Bytes { get; init; } = 64L * 1024 * 1024;
    internal long GlobalBytes { get; init; } = 128L * 1024 * 1024;
    internal int ControlFrames { get; init; } = 16;
    internal long ControlBytes { get; init; } = 8L * 1024 * 1024;
    internal TimeSpan SendTimeout { get; init; } = TimeSpan.FromMinutes(2);
    internal TimeSpan CancellationGrace { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>One bounded, ordered writer per socket, with a reserved control lane.</summary>
internal sealed class CliSocketSendQueue(CliSocketQueueLimits? limits = null) : IConnectionSendQueue, IAsyncDisposable
{
    private readonly CliSocketQueueLimits _limits = limits ?? new();
    private readonly object _sync = new();
    private readonly Dictionary<WebSocket, Sender> _senders = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, WebSocket> _peers = new(StringComparer.Ordinal);
    private WebSocket? _relay;
    private long _bytes, _controlBytes;
    private int _frames, _controlFrames;
    private Task? _dispose;
    private bool _closed;
    public event Action<WebSocket, string>? Failed;
    public int MaximumMessageBytes => (int)Math.Min(int.MaxValue, _limits.Bytes);

    public Task SendTextAsync(WebSocket socket, string text, ConnectionEnvelope? envelope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length > MaximumMessageBytes) return Reject(socket, "Outbound frame exceeds the connection limit.");
        var frame = new Frame(text, null, Encoding.UTF8.GetByteCount(text), envelope != null && ConnectionShutdownControl.IsControl(envelope), token);
        if (envelope?.Type is ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.ToolInvoke)
            frame.Request = new(envelope.Id, envelope.SourceDeviceId, string.IsNullOrEmpty(envelope.TargetDeviceId) ? null : envelope.TargetDeviceId);
        if (envelope?.Type == ConnectionMessageTypes.SessionCancel)
        {
            var request = ConnectionMessageSerializer.DeserializeBody<SessionCancelBody>(envelope)?.RequestId ?? envelope.ReplyTo;
            if (!string.IsNullOrWhiteSpace(request)) frame.Cancels = new(request, envelope.SourceDeviceId, string.IsNullOrEmpty(envelope.TargetDeviceId) ? null : envelope.TargetDeviceId);
        }
        return Enqueue(socket, frame);
    }
    public Task SendBinaryAsync(WebSocket socket, byte[] bytes, CancellationToken token) => Enqueue(socket, new Frame(null, bytes, bytes.Length, false, token));

    private Task Enqueue(WebSocket socket, Frame frame)
    {
        Sender? sender; string? error = null;
        lock (_sync)
        {
            if (_closed || socket.State != WebSocketState.Open) return Task.FromException(new ConnectionTransportException("The connection is closed."));
            frame.Token.ThrowIfCancellationRequested();
            if (!_senders.TryGetValue(socket, out sender))
            {
                if (_senders.Count >= 128) error = "Too many active socket writers.";
                else { sender = new(socket); _senders.Add(socket, sender); sender.Worker = Task.Run(() => WriteAsync(sender)); }
            }
            if (error == null)
            {
                if (sender!.Failure != null) return Task.FromException(sender.Failure);
                if (frame.Request != null && (sender.Cancelled.Contains(frame.Request) || sender.Cancelled.Contains(frame.Request with { Target = null })))
                    return Task.FromException(new ConnectionRequestCancelledException());
                if (frame.Control
                    ? frame.Size > _limits.ControlBytes || sender.ControlCount >= _limits.ControlFrames || sender.ControlBytes + frame.Size > _limits.ControlBytes || _controlFrames >= 128 || _controlBytes + frame.Size > 2 * _limits.ControlBytes
                    : frame.Size > _limits.Bytes || sender.Count >= _limits.Frames || sender.Bytes + frame.Size > _limits.Bytes || _frames >= 8192 || _bytes + frame.Size > _limits.GlobalBytes)
                    error = "Outbound connection backlog exceeded its frame or byte limit.";
                else
                {
                    if (frame.Cancels != null)
                    {
                        if (sender.Cancelled.Count >= 1024 && !sender.Cancelled.Contains(frame.Cancels))
                            error = "Connection cancellation history reached its limit; reconnect before issuing more requests.";
                        else
                        {
                            sender.Cancelled.Add(frame.Cancels);
                            foreach (var pending in sender.Normal.Where(item => item.Request is { } request && request.Id == frame.Cancels.Id && request.Source == frame.Cancels.Source &&
                                (frame.Cancels.Target == null || request.Target == frame.Cancels.Target)).ToArray())
                            { sender.Normal.Remove(pending.Node!); Finish(pending, new ConnectionRequestCancelledException()); }
                        }
                    }
                    if (error == null)
                    {
                        frame.Node = (frame.Control ? sender.Controls : sender.Normal).AddLast(frame);
                        frame.Sender = sender; Add(frame); sender.Signal.Release();
                        frame.Deadline = new CancellationTokenSource(frame.Control ? _limits.CancellationGrace : _limits.SendTimeout);
                        frame.TimeoutRegistration = frame.Deadline.Token.Register(() => Expire(frame));
                        frame.CancellationRegistration = frame.Token.Register(() => Cancel(frame));
                        if (frame.Finished) { frame.TimeoutRegistration.Unregister(); frame.CancellationRegistration.Unregister(); }
                    }
                }
            }
        }
        if (error != null) return Reject(socket, error);
        return frame.Completion.Task;
    }

    private Task Reject(WebSocket socket, string message)
    {
        var failure = new ConnectionTransportException(message);
        Sender? sender; lock (_sync) _senders.TryGetValue(socket, out sender);
        if (sender != null) Fail(sender, failure); else { try { socket.Abort(); } catch (ObjectDisposedException) { } }
        return Task.FromException(failure);
    }

    private void Add(Frame frame)
    {
        var sender = frame.Sender!;
        if (frame.Control) { sender.ControlCount++; sender.ControlBytes += frame.Size; _controlFrames++; _controlBytes += frame.Size; }
        else { sender.Count++; sender.Bytes += frame.Size; _frames++; _bytes += frame.Size; }
    }
    private void Finish(Frame frame, Exception? failure = null, bool cancelled = false)
    {
        // Called under _sync. Registrations are unregistered without waiting for
        // callbacks that may already be trying to take this same lock.
        if (frame.Finished) return;
        frame.Finished = true; frame.CancellationRegistration.Unregister(); frame.TimeoutRegistration.Unregister(); frame.Deadline?.Dispose();
        var sender = frame.Sender!;
        if (frame.Control) { sender.ControlCount--; sender.ControlBytes -= frame.Size; _controlFrames--; _controlBytes -= frame.Size; }
        else { sender.Count--; sender.Bytes -= frame.Size; _frames--; _bytes -= frame.Size; }
        sender.Capacity.TrySetResult(); sender.Capacity = Signal();
        if (cancelled) frame.Completion.TrySetCanceled(frame.Token);
        else if (failure != null) frame.Completion.TrySetException(failure);
        else frame.Completion.TrySetResult();
    }
    private void Cancel(Frame frame)
    {
        Sender? fail = null;
        lock (_sync)
        {
            if (frame.Finished || frame.Sender?.Failure != null) return;
            if (frame.Control) fail = frame.Sender;
            else if (frame.Active) frame.Deadline?.CancelAfter(_limits.CancellationGrace);
            else { frame.Node!.List!.Remove(frame.Node); Finish(frame, cancelled: true); }
        }
        if (fail != null) Fail(fail, new ConnectionTransportException("A cancellation control could not be delivered before its deadline."));
    }
    private void Expire(Frame frame)
    {
        Sender? sender;
        lock (_sync) { if (frame.Finished) return; sender = frame.Sender; }
        Fail(sender!, new ConnectionTransportException("The connection send or queue deadline expired."));
    }
    private void Fail(Sender sender, ConnectionTransportException failure)
    {
        Frame[] queued;
        lock (_sync)
        {
            if (sender.Failure != null) return;
            sender.Failure = failure;
            queued = sender.Normal.Concat(sender.Controls).ToArray();
            sender.Normal.Clear(); sender.Controls.Clear();
        }
        // Cancel owning turns before waking producers: this is an outbound
        // delivery failure, not a transient model error that should be retried.
        if (Failed != null) foreach (Action<WebSocket, string> callback in Failed.GetInvocationList())
        {
            try { callback(sender.Socket, failure.Message); }
            catch (Exception ex) { AutomatonDebug.LogWarning($"Connection failure callback failed: {ex.Message}"); }
        }
        lock (_sync) { foreach (var frame in queued) Finish(frame, failure); sender.Capacity.TrySetResult(); }
        try { sender.Stop.Cancel(); } catch (Exception ex) when (ex is AggregateException or ObjectDisposedException) { }
        finally { try { sender.Socket.Abort(); } catch (ObjectDisposedException) { } }
    }

    private async Task WriteAsync(Sender sender)
    {
        try
        {
            while (true)
            {
                await sender.Signal.WaitAsync(sender.Stop.Token).ConfigureAwait(false);
                Frame? frame;
                lock (_sync)
                {
                    var lane = sender.Controls.Count > 0 ? sender.Controls : sender.Normal;
                    frame = lane.First?.Value;
                    if (frame == null) continue;
                    lane.RemoveFirst(); frame.Active = true;
                    if (frame.Token.IsCancellationRequested && !frame.Control) { Finish(frame, cancelled: true); continue; }
                }
                Exception? error = null;
                try
                {
                    var bytes = frame.Text == null ? frame.Binary! : Encoding.UTF8.GetBytes(frame.Text);
                    await sender.Socket.SendAsync(bytes, frame.Text == null ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, sender.Stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; Fail(sender, new ConnectionTransportException("Connection write failed: " + ex.Message)); }
                finally { lock (_sync) Finish(frame, sender.Failure ?? error, cancelled: sender.Failure == null && error == null && frame.Token.IsCancellationRequested); }
                if (sender.Failure != null) break;
            }
        }
        catch (OperationCanceledException) when (sender.Stop.IsCancellationRequested) { }
    }

    public void BindPeer(string peer, WebSocket socket, bool relay = false)
    {
        lock (_sync) { if (_closed) return; if (_peers.Count < 128 || _peers.ContainsKey(peer)) _peers[peer] = socket; if (relay) _relay = socket; }
    }
    public void FailPeer(string peer, string reason) => CapturePeerFailure(peer)?.Invoke(reason);
    public Action<string>? CapturePeerFailure(string peer)
    {
        WebSocket? socket; lock (_sync) socket = _peers.GetValueOrDefault(peer) ?? _relay;
        if (socket == null) return null;
        return reason =>
        {
            Sender? sender;
            lock (_sync)
            {
                if (_closed || socket.State != WebSocketState.Open || !ReferenceEquals(socket, _peers.GetValueOrDefault(peer) ?? _relay)) return;
                sender = _senders.GetValueOrDefault(socket);
            }
            if (sender != null) Fail(sender, new ConnectionTransportException(reason));
            else
            {
                if (Failed != null) foreach (Action<WebSocket, string> callback in Failed.GetInvocationList())
                {
                    try { callback(socket, reason); }
                    catch (Exception ex) { AutomatonDebug.LogWarning($"Connection failure callback failed: {ex.Message}"); }
                }
                try { socket.Abort(); } catch (ObjectDisposedException) { }
            }
        };
    }
    public async Task WaitForCapacityAsync(string peer, CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (_sync)
            {
                if (_closed) throw new OperationCanceledException("Socket writer stopped.", token);
                var socket = _peers.GetValueOrDefault(peer) ?? _relay;
                if (socket == null || !_senders.TryGetValue(socket, out var sender)) return;
                if (sender.Failure != null) throw sender.Failure;
                if (sender.Count < Math.Max(1, _limits.Frames / 4) && sender.Bytes < Math.Max(1, _limits.Bytes / 4)) return;
                wait = sender.Capacity.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }
    public async Task CloseAsync(WebSocket socket)
    {
        Sender? sender;
        lock (_sync)
        {
            _senders.TryGetValue(socket, out sender);
            foreach (var peer in _peers.Where(pair => ReferenceEquals(pair.Value, socket)).Select(pair => pair.Key).ToArray()) _peers.Remove(peer);
            if (ReferenceEquals(_relay, socket)) _relay = null;
        }
        if (sender == null) return;
        Fail(sender, new ConnectionTransportException("Connection closed."));
        await sender.Worker.ConfigureAwait(false);
        lock (_sync) _senders.Remove(socket);
        if (Interlocked.Exchange(ref sender.ResourcesClosed, 1) == 0) { sender.Stop.Dispose(); sender.Signal.Dispose(); }
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null; Task dispose;
        lock (_sync)
        {
            _closed = true;
            if (_dispose == null) { completion = Signal(); _dispose = completion.Task; }
            dispose = _dispose;
        }
        if (completion != null) _ = CloseAllAsync(completion);
        return new(dispose);
    }
    private async Task CloseAllAsync(TaskCompletionSource completion)
    {
        try
        {
            WebSocket[] sockets; lock (_sync) { sockets = _senders.Keys.ToArray(); _peers.Clear(); _relay = null; }
            await Task.WhenAll(sockets.Select(CloseAsync)).ConfigureAwait(false); completion.TrySetResult();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
    }
    internal (int Frames, long Bytes, int Controls) Pending { get { lock (_sync) return (_frames, _bytes, _controlFrames); } }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Sender(WebSocket socket)
    {
        internal readonly WebSocket Socket = socket;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly SemaphoreSlim Signal = new(0);
        internal readonly LinkedList<Frame> Normal = [], Controls = [];
        internal TaskCompletionSource Capacity = CliSocketSendQueue.Signal();
        internal Task Worker = Task.CompletedTask;
        internal int Count, ControlCount;
        internal long Bytes, ControlBytes;
        internal ConnectionTransportException? Failure;
        internal readonly HashSet<RequestKey> Cancelled = [];
        internal int ResourcesClosed;
    }
    private sealed class Frame(string? text, byte[]? binary, int size, bool control, CancellationToken token)
    {
        internal readonly string? Text = text;
        internal readonly byte[]? Binary = binary;
        internal readonly int Size = size;
        internal readonly bool Control = control;
        internal readonly CancellationToken Token = token;
        internal readonly TaskCompletionSource Completion = Signal();
        internal Sender? Sender;
        internal LinkedListNode<Frame>? Node;
        internal CancellationTokenSource? Deadline;
        internal CancellationTokenRegistration CancellationRegistration, TimeoutRegistration;
        internal bool Active, Finished;
        internal RequestKey? Request, Cancels;
    }
    private sealed record RequestKey(string Id, string Source, string? Target);
}
