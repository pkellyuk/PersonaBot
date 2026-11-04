using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Automaton.Cli.Services;

internal sealed class Loopback : IDisposable
{
    private readonly TcpClient _client, _server;
    private readonly PausableStream _clientStream;
    internal WebSocket Client { get; }
    private WebSocket Server { get; }
    internal Loopback()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            var accept = listener.AcceptTcpClientAsync();
            _client = new TcpClient(); _client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            _server = accept.GetAwaiter().GetResult(); _client.SendBufferSize = 4096; _server.ReceiveBufferSize = 4096;
            _clientStream = new(_client.GetStream());
            Client = WebSocket.CreateFromStream(_clientStream, false, null, Timeout.InfiniteTimeSpan);
            Server = WebSocket.CreateFromStream(_server.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        }
        finally { listener.Stop(); }
    }
    internal async Task<string> RoundTrip(CliSocketSendQueue queue, string text, bool slow)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serving = Task.Run(async () =>
        {
            if (slow) await Task.Delay(25, timeout.Token);
            var received = await Read(Server, timeout.Token);
            await Server.SendAsync(Encoding.UTF8.GetBytes(received), WebSocketMessageType.Text, true, timeout.Token);
        });
        var receiving = Read(Client, timeout.Token);
        await queue.SendTextAsync(Client, text, null, timeout.Token); var reply = await receiving; await serving;
        return reply;
    }
    internal async Task CancelBlockedWrite(CliSocketSendQueue queue)
    {
        // All ordinary traffic uses real loopback TCP. This fault is injected at
        // its stream write boundary, independent of OS buffer/window heuristics.
        using var cancellation = new CancellationTokenSource();
        _clientStream.BlockWrites = true;
        var send = queue.SendTextAsync(Client, new string('x', 1024 * 1024), null, cancellation.Token);
        await _clientStream.WriteBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (send.IsCompleted) throw new Exception("Active write was not blocked before cancellation.");
        cancellation.Cancel();
        try { await send.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is OperationCanceledException or Automaton.Core.Interfaces.ConnectionTransportException) { }
        if (!send.IsCompleted) throw new Exception("Blocked send did not terminate.");
    }
    private static async Task<string> Read(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096]; using var text = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType != WebSocketMessageType.Text || text.Length + result.Count > 2 * 1024 * 1024) throw new Exception("Unexpected loopback frame.");
            text.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(text.ToArray());
        }
    }
    public void Dispose() { Client.Abort(); Server.Abort(); Client.Dispose(); Server.Dispose(); _client.Dispose(); _server.Dispose(); }

    private sealed class PausableStream(Stream inner) : Stream
    {
        internal bool BlockWrites;
        internal readonly TaskCompletionSource WriteBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => inner.ReadAsync(buffer, offset, count, token);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (BlockWrites) { WriteBlocked.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            await inner.WriteAsync(buffer, token);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
