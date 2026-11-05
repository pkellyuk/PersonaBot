using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Automaton.Cli.Services;
using Automaton.Core.Services;
using Automaton.Mcp.Client;
using Automaton.Mcp.Transport;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class McpWebSocketTests
{
    [Fact]
    public async Task Custom_WebSocket_transport_connects_calls_and_drains_its_receive_loop_on_shutdown()
    {
        await using var server = new Server(); var registry = new ToolRegistry();
        await using (var host = new CliMcpHost(registry))
        {
            var status = await host.ConnectAsync(new() { Name = "socket", Transport = "ws", Url = server.Url, ToolTimeoutSeconds = 2 }, default);
            Assert.Equal("2026-07-28", status.Protocol);
            var tool = (await registry.GetToolAsync("mcp_socket_echo"))!;
            Assert.Equal("α+😀", (await tool.ExecuteAsync("{\"text\":\"α+😀\"}", new() { AskPermissionCallback = _ => Task.CompletedTask })).Output);
        }
        await server.Completed.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(1, server.Calls); Assert.Empty(await registry.GetToolIdsAsync());
    }

    [Fact]
    public async Task Oversized_WebSocket_frames_close_the_connection_without_fallback()
    {
        await using var server = new Server(oversize: true);
        await using (var client = new McpClient(new WebSocketTransport(server.Url, new Dictionary<string, string>(), "socket", 1024), "socket", new()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.InitializeAsync(default).WaitAsync(TimeSpan.FromSeconds(3)));
        await server.Completed.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(0, server.Calls);
    }

    private sealed class Server : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        internal Task Completed { get; }
        internal string Url { get; }
        internal int Calls;
        internal Server(bool oversize = false)
        {
            _listener.Start(); Url = $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/mcp"; Completed = Serve(oversize);
        }
        private async Task Serve(bool oversize)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token); using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string? key = null;
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) key = line[(line.IndexOf(':') + 1)..].Trim();
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: mcp\r\n\r\n"), _stop.Token);
                using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: "mcp", TimeSpan.FromSeconds(30));
                var bytes = new byte[4096]; using var message = new MemoryStream();
                while (!_stop.IsCancellationRequested)
                {
                    var part = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), _stop.Token);
                    if (part.MessageType == WebSocketMessageType.Close) { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", _stop.Token); return; }
                    message.Write(bytes, 0, part.Count); if (!part.EndOfMessage) continue;
                    var request = JsonNode.Parse(message.ToArray())!.AsObject(); message.SetLength(0); var id = request["id"]; if (id == null) continue;
                    var method = request["method"]!.GetValue<string>(); if (method == "tools/call") Calls++;
                    JsonObject result = method switch
                    {
                        "server/discover" => new() { ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } },
                        "tools/list" => new() { ["tools"] = new JsonArray(new JsonObject { ["name"] = "echo", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
                        _ => new() { ["resultType"] = "complete", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request["params"]!["arguments"]!["text"]!.GetValue<string>() }) }
                    };
                    var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString();
                    await socket.SendAsync(Encoding.UTF8.GetBytes(oversize ? new string('x', 2048) : json), WebSocketMessageType.Text, true, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (WebSocketException) { /* Peer cancellation can abort a custom transport without a close handshake. */ }
        }
        public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); await Completed; _stop.Dispose(); }
    }
}
