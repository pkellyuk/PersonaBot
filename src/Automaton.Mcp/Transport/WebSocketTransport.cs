using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;

namespace Automaton.Mcp.Transport;

/// <summary>
/// MCP WebSocket transport (ws:// or wss://). Each JSON-RPC message travels as one text
/// frame in either direction. WebSocket is a community MCP transport (not in the base
/// spec) but is common for locally hosted and embedded servers.
/// </summary>
public sealed class WebSocketTransport : IMcpTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly string _logName;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly int? _maximumMessageBytes;
    private Task _receiveTask = Task.CompletedTask;

    private ClientWebSocket? _socket;
    private bool _closedRaised;
    private bool _disposed;

    public event Action<JsonObject>? MessageReceived;
    public event Action<string>? Closed;

    public WebSocketTransport(string url, IReadOnlyDictionary<string, string> headers, string logName, int? maximumMessageBytes = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("URL must not be empty.", nameof(url));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeWs && endpoint.Scheme != Uri.UriSchemeWss))
        {
            throw new ArgumentException($"'{url}' is not a valid ws(s) URL.", nameof(url));
        }

        _endpoint = endpoint;
        _headers = headers ?? new Dictionary<string, string>();
        _logName = string.IsNullOrWhiteSpace(logName) ? endpoint.Host : logName;
        _maximumMessageBytes = maximumMessageBytes;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][WebSocketTransport.StartAsync] Entering for '{_logName}' -> {_endpoint}");

        var socket = new ClientWebSocket();
        // The MCP community convention advertises the "mcp" subprotocol; servers that don't
        // negotiate subprotocols simply ignore it.
        socket.Options.AddSubProtocol("mcp");

        foreach (var header in _headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key))
            {
                continue;
            }

            socket.Options.SetRequestHeader(header.Key, header.Value);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(_endpoint, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            var reason = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? $"connect timed out after {ConnectTimeout.TotalSeconds:0}s"
                : ex.Message;
            AutomatonDebug.LogError($"[MCP][WebSocketTransport.StartAsync] Failed to connect '{_logName}': {reason}");
            throw new InvalidOperationException($"Failed to connect to MCP WebSocket server '{_logName}' ({_endpoint}): {reason}", ex);
        }

        _socket = socket;
        var lifetime = _lifetimeCts.Token;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, lifetime), CancellationToken.None);

        AutomatonDebug.Log($"[MCP][WebSocketTransport.StartAsync] Connected '{_logName}' (subprotocol='{socket.SubProtocol ?? "none"}')");
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var socket = _socket;
        if (socket == null || socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException($"MCP WebSocket to '{_logName}' is not open (state={socket?.State.ToString() ?? "not connected"}).");
        }

        var payload = Encoding.UTF8.GetBytes(message.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][WebSocketTransport.ReceiveLoop] Started for '{_logName}'");

        var buffer = new byte[64 * 1024];
        using var messageBuilder = new MemoryStream();

        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                    .ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    RaiseClosed($"server closed the connection ({result.CloseStatus}: {result.CloseStatusDescription})");
                    return;
                }

                if (_maximumMessageBytes is int maximum && result.Count > maximum - messageBuilder.Length)
                    throw new IOException("MCP WebSocket message exceeded its byte limit.");
                messageBuilder.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var text = Encoding.UTF8.GetString(messageBuilder.GetBuffer(), 0, (int)messageBuilder.Length);
                messageBuilder.SetLength(0);

                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                JsonObject? parsed = null;
                try
                {
                    parsed = JsonNode.Parse(text) as JsonObject;
                }
                catch (JsonException ex)
                {
                    AutomatonDebug.LogWarning($"[MCP][WebSocketTransport.ReceiveLoop] '{_logName}' sent invalid JSON ({ex.Message}): {Truncate(text, 300)}");
                }

                if (parsed != null)
                {
                    MessageReceived?.Invoke(parsed);
                }
            }

            RaiseClosed($"socket left open state (state={socket.State})");
        }
        catch (OperationCanceledException)
        {
            RaiseClosed("transport disposed");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[MCP][WebSocketTransport.ReceiveLoop] '{_logName}' receive loop ended: {ex.Message}");
            RaiseClosed(ex.Message);
        }
        finally
        {
            AutomatonDebug.Log($"[MCP][WebSocketTransport.ReceiveLoop] Exiting for '{_logName}'");
        }
    }

    private void RaiseClosed(string reason)
    {
        if (_closedRaised)
        {
            return;
        }

        _closedRaised = true;
        AutomatonDebug.Log($"[MCP][WebSocketTransport] Closed '{_logName}': {reason}");
        Closed?.Invoke(reason);
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][WebSocketTransport.DisposeAsync] Entering for '{_logName}'");

        _lifetimeCts.Cancel();

        var socket = _socket;
        _socket = null;
        if (socket != null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "client shutting down", closeCts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log($"[MCP][WebSocketTransport.DisposeAsync] Close handshake skipped: {ex.Message}");
            }
            finally
            {
                socket.Dispose();
            }
        }

        await _receiveTask.ConfigureAwait(false);
        _lifetimeCts.Dispose();
        AutomatonDebug.Log($"[MCP][WebSocketTransport.DisposeAsync] Exiting for '{_logName}'");
    }
}
