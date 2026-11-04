using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Automaton.Cli.Tests;

internal sealed class McpHttpFixture : IAsyncDisposable
{
    internal sealed record Request(string Method, Dictionary<string, string> Headers, JsonObject? Body);
    internal sealed record Reply(int Status, string Body, bool Sse = false, bool KeepOpen = false, string? Session = null);
    internal readonly ConcurrentQueue<Request> Requests = new();
    internal readonly TaskCompletionSource StreamClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;
    internal string Url { get; }
    internal McpHttpFixture(Func<Request, Reply> respond)
    {
        _listener.Start(); Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/mcp";
        _serving = Serve(respond);
    }
    private async Task Serve(Func<Request, Reply> respond)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token); using var stream = client.GetStream();
                var header = new List<byte>(); var one = new byte[1];
                while (header.Count < 65536)
                {
                    await stream.ReadExactlyAsync(one, _stop.Token); header.Add(one[0]);
                    if (header.Count >= 4 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
                }
                var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
                var headers = lines.Skip(1).Where(line => line.Contains(':')).ToDictionary(line => line[..line.IndexOf(':')], line => line[(line.IndexOf(':') + 1)..].Trim(), StringComparer.OrdinalIgnoreCase);
                var length = headers.TryGetValue("Content-Length", out var value) ? int.Parse(value) : 0;
                Xunit.Assert.InRange(length, 0, 1000000); var bytes = new byte[length]; if (length > 0) await stream.ReadExactlyAsync(bytes, _stop.Token);
                var request = new Request(lines[0].Split(' ')[0], headers, length > 0 ? JsonNode.Parse(bytes) as JsonObject : null); Requests.Enqueue(request);
                var reply = respond(request); var content = Encoding.UTF8.GetBytes(reply.Body);
                var responseHeaders = Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} Fixture\r\nContent-Type: {(reply.Sse ? "text/event-stream" : "application/json")}\r\n" +
                    (reply.KeepOpen ? "" : $"Content-Length: {content.Length}\r\n") + (reply.Session == null ? "" : $"Mcp-Session-Id: {reply.Session}\r\n") + "Connection: close\r\n\r\n");
                await stream.WriteAsync(responseHeaders, _stop.Token); await stream.WriteAsync(content, _stop.Token); await stream.FlushAsync(_stop.Token);
                if (reply.KeepOpen) { await stream.ReadAsync(one, _stop.Token); StreamClosed.TrySetResult(); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (IOException) when (_stop.IsCancellationRequested) { }
    }
    internal static Reply Result(Request request, JsonObject result, bool sse = false, bool keepOpen = false, string? session = null)
    {
        var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request.Body!["id"]!.DeepClone(), ["result"] = result }.ToJsonString();
        return new(200, sse ? "data: " + json + "\n\n" : json, sse, keepOpen, session);
    }
    public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); await _serving; _stop.Dispose(); }
}
