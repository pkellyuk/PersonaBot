using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Automaton.Mcp.Transport;

namespace Automaton.Mcp.Client;

/// <summary>
/// Minimal MCP client: initialize handshake, tools/list (with pagination) and tools/call
/// over any <see cref="IMcpTransport"/>. JSON-RPC request/response correlation is done
/// here; server-initiated requests (sampling, roots, elicitation) are answered with
/// "method not found" since this client does not support them.
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private const string ProtocolVersion = "2025-06-18";
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);

    private readonly IMcpTransport _transport;
    private readonly string _serverName;
    private readonly McpClientOptions? _options;
    private bool _modern;
    private string _protocolVersion = ProtocolVersion;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pendingRequests = new();

    private long _nextRequestId;
    private bool _initialized;
    private bool _disposed;
    private volatile string? _closedReason;

    /// <summary>Server name/version reported during initialize, for diagnostics.</summary>
    public string? ServerInfo { get; private set; }
    public string NegotiatedProtocolVersion => _protocolVersion;

    /// <summary>Raised when the underlying transport closes (process died, stream ended).</summary>
    public event Action<string>? ConnectionClosed;

    public McpClient(IMcpTransport transport, string serverName, McpClientOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _serverName = string.IsNullOrWhiteSpace(serverName) ? "mcp-server" : serverName;
        _options = options;
        if (options != null && (options.MaximumTools < 1 || options.MaximumListPages < 1 || options.DiscoveryTimeout <= TimeSpan.Zero))
            throw new ArgumentException("MCP limits must be positive.", nameof(options));
        _transport.MessageReceived += OnMessageReceived;
        _transport.Closed += OnTransportClosed;
    }

    /// <summary>
    /// Starts the transport and performs the MCP initialize handshake.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][McpClient.InitializeAsync] Entering for '{_serverName}'");

        await _transport.StartAsync(cancellationToken).ConfigureAwait(false);

        if (_options != null && await TryDiscoverAsync(cancellationToken).ConfigureAwait(false))
        {
            _initialized = true;
            return;
        }

        _protocolVersion = _options == null ? ProtocolVersion : "2025-11-25";
        if (_transport is HttpTransport http) http.NegotiatedProtocolVersion = _options == null ? null : _protocolVersion;

        var initializeParams = new JsonObject
        {
            ["protocolVersion"] = _protocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "Automaton",
                ["version"] = typeof(McpClient).Assembly.GetName().Version?.ToString() ?? "0.0.0"
            }
        };

        var result = await SendRequestAsync("initialize", initializeParams, DefaultRequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        var serverInfo = result["serverInfo"];
        if (serverInfo != null)
        {
            ServerInfo = $"{serverInfo["name"]?.GetValue<string>() ?? "unknown"} {serverInfo["version"]?.GetValue<string>() ?? string.Empty}".Trim();
        }

        var negotiatedVersion = result["protocolVersion"]?.GetValue<string>() ?? "unknown";
        if (_options != null && negotiatedVersion is not ("2025-11-25" or "2025-06-18" or "2025-03-26" or "2024-11-05"))
            throw new NotSupportedException($"MCP server selected unsupported protocol '{negotiatedVersion}'.");
        _protocolVersion = negotiatedVersion;
        if (_options != null && _transport is HttpTransport legacyHttp) legacyHttp.NegotiatedProtocolVersion = _protocolVersion;
        AutomatonDebug.Log($"[MCP][McpClient.InitializeAsync] '{_serverName}' initialized: server={ServerInfo}, protocol={negotiatedVersion}");

        await SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        _initialized = true;

        AutomatonDebug.Log($"[MCP][McpClient.InitializeAsync] Exiting for '{_serverName}'");
    }

    /// <summary>
    /// Lists every tool the server advertises, following pagination cursors.
    /// </summary>
    public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        AutomatonDebug.Log($"[MCP][McpClient.ListToolsAsync] Entering for '{_serverName}'");

        var tools = new List<McpToolInfo>();
        string? cursor = null;
        var pages = 0;
        var cursors = new HashSet<string>(StringComparer.Ordinal);

        do
        {
            if (_options != null && ++pages > _options.MaximumListPages) throw new InvalidDataException("MCP tool listing exceeded its page limit.");
            var listParams = new JsonObject();
            if (!string.IsNullOrEmpty(cursor))
            {
                listParams["cursor"] = cursor;
            }

            var result = await SendRequestAsync("tools/list", listParams, DefaultRequestTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (result["tools"] is JsonArray toolsArray)
            {
                foreach (var node in toolsArray)
                {
                    if (node is not JsonObject toolObject)
                    {
                        continue;
                    }

                    var name = toolObject["name"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var inputSchemaNode = toolObject["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
                    tools.Add(new McpToolInfo
                    {
                        Name = name,
                        Title = toolObject["title"]?.GetValue<string>(),
                        Description = toolObject["description"]?.GetValue<string>() ?? string.Empty,
                        InputSchema = JsonSerializer.Deserialize<JsonElement>(inputSchemaNode.ToJsonString())
                    });
                    if (_options != null && tools.Count > _options.MaximumTools) throw new InvalidDataException("MCP tool listing exceeded its tool limit.");
                }
            }

            cursor = result["nextCursor"]?.GetValue<string>();
            if (_options != null && !string.IsNullOrEmpty(cursor) && !cursors.Add(cursor)) throw new InvalidDataException("MCP tool listing repeated a pagination cursor.");
        }
        while (!string.IsNullOrEmpty(cursor));
        if (_options != null && _transport is HttpTransport toolHttp) tools = toolHttp.SetToolSchemas(tools);

        AutomatonDebug.Log($"[MCP][McpClient.ListToolsAsync] '{_serverName}' advertises {tools.Count} tool(s)");
        return tools;
    }

    /// <summary>
    /// Calls a tool and flattens its content blocks to text.
    /// </summary>
    public async Task<McpToolCallResult> CallToolAsync(
        string toolName,
        string argumentsJson,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new ArgumentException("Tool name must not be empty.", nameof(toolName));
        }

        EnsureInitialized();
        AutomatonDebug.Log($"[MCP][McpClient.CallToolAsync] Entering: server='{_serverName}', tool='{toolName}', argsLength={argumentsJson?.Length ?? 0}");

        JsonObject arguments;
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            arguments = new JsonObject();
        }
        else
        {
            try
            {
                arguments = JsonNode.Parse(argumentsJson) as JsonObject ?? (_options == null ? new JsonObject() : throw new ArgumentException("MCP tool arguments must be a JSON object."));
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Tool arguments are not valid JSON: {ex.Message}", nameof(argumentsJson), ex);
            }
        }

        var callParams = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments
        };

        var result = await SendRequestAsync("tools/call", callParams, timeout, cancellationToken).ConfigureAwait(false);

        var (text, images) = McpContent.Read(result);
        var callResult = new McpToolCallResult
        {
            IsError = result["isError"]?.GetValue<bool>() ?? false,
            Text = text,
            Images = images
        };

        AutomatonDebug.Log($"[MCP][McpClient.CallToolAsync] Exiting: tool='{toolName}', isError={callResult.IsError}, " +
            $"outputLength={callResult.Text.Length}, images={callResult.Images.Count}");
        return callResult;
    }

    private async Task<JsonObject> SendRequestAsync(
        string method,
        JsonObject? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();

        if (_modern)
        {
            parameters ??= new JsonObject();
            parameters["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = _protocolVersion,
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "Automaton CLI", ["version"] = typeof(McpClient).Assembly.GetName().Version?.ToString() ?? "0.0.0" },
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
            };
        }

        var requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = method
        };
        if (parameters != null)
        {
            message["params"] = parameters;
        }

        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = completion;
        var received = false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            // Bounded clients apply the same deadline to sending/reading HTTP bodies,
            // rather than starting it only after SendAsync has returned.
            await _transport.SendAsync(message, _options == null ? cancellationToken : timeoutCts.Token).ConfigureAwait(false);

            await using var registration = timeoutCts.Token.Register(() =>
            {
                if (_options != null && cancellationToken.IsCancellationRequested)
                { completion.TrySetCanceled(cancellationToken); return; }
                var reason = cancellationToken.IsCancellationRequested
                    ? "request was cancelled"
                    : $"request timed out after {timeout.TotalSeconds:0}s";
                completion.TrySetException(new TimeoutException($"MCP '{method}' on '{_serverName}': {reason}."));
            });

            var response = await completion.Task.ConfigureAwait(false);
            received = true;

            if (response["error"] is JsonObject error)
            {
                var code = error["code"] is JsonValue codeValue && codeValue.TryGetValue<long>(out var longCode) ? longCode :
                    error["code"] is JsonValue intValue && intValue.TryGetValue<int>(out var intCode) ? intCode : 0;
                var errorMessage = error["message"]?.GetValue<string>() ?? "unknown error";
                if (_options != null) throw new McpRequestException(code, $"MCP '{method}' on '{_serverName}' failed ({code}): {errorMessage}", error["data"]?.DeepClone() as JsonObject);
                throw new InvalidOperationException($"MCP '{method}' on '{_serverName}' failed ({code}): {errorMessage}");
            }

            var result = response["result"] as JsonObject ?? new JsonObject();
            if (_options != null && result["resultType"] is JsonNode resultType && resultType.GetValue<string>() != "complete")
                throw new NotSupportedException($"MCP returned '{resultType}'; this CLI does not advertise sampling, elicitation, roots or task extensions.");
            return result;
        }
        catch (OperationCanceledException) when (_options != null && !cancellationToken.IsCancellationRequested)
        { throw new TimeoutException($"MCP '{method}' on '{_serverName}' timed out."); }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
            if (_options != null && !received && _transport is StdioTransport or WebSocketTransport)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await SendNotificationAsync("notifications/cancelled", new JsonObject { ["requestId"] = requestId }, cancel.Token).ConfigureAwait(false); }
                catch (Exception) { /* Closing the owned transport is the remaining cancellation boundary. */ }
            }
        }
    }

    private async Task<bool> TryDiscoverAsync(CancellationToken token)
    {
        _modern = true;
        _protocolVersion = "2026-07-28";
        try
        {
            var result = await SendRequestAsync("server/discover", new JsonObject(), _options!.DiscoveryTimeout, token).ConfigureAwait(false);
            var versions = result["supportedVersions"] as JsonArray ?? throw new InvalidDataException("MCP discovery omitted supported versions.");
            if (!versions.Any(value => value?.GetValue<string>() == _protocolVersion)) throw new NotSupportedException("No supported modern MCP protocol version was advertised.");
            var info = result["_meta"]?["io.modelcontextprotocol/serverInfo"];
            ServerInfo = info == null ? null : $"{info["name"]?.GetValue<string>()} {info["version"]?.GetValue<string>()}".Trim();
            return true;
        }
        catch (McpRequestException ex) when (ex.Code is >= -32099 and <= -32020)
        { throw new NotSupportedException("The server speaks modern MCP but rejected discovery. No legacy fallback or tool call was attempted.", ex); }
        catch (Exception ex) when (ex is McpRequestException || ex is TimeoutException && _transport is not HttpTransport || ex is McpHttpException { StatusCode: 400 or 404 or 405 })
        { token.ThrowIfCancellationRequested(); _modern = false; return false; }
    }

    private Task SendNotificationAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters != null)
        {
            message["params"] = parameters;
        }

        return _transport.SendAsync(message, cancellationToken);
    }

    private void OnMessageReceived(JsonObject message)
    {
        // Response to one of our requests?
        var idNode = message["id"];
        var hasMethod = message["method"] != null;

        if (idNode != null && !hasMethod)
        {
            if (TryGetRequestId(idNode, out var requestId) &&
                _pendingRequests.TryGetValue(requestId, out var completion))
            {
                completion.TrySetResult(message);
            }
            else
            {
                AutomatonDebug.LogWarning($"[MCP][McpClient.OnMessageReceived] '{_serverName}' sent a response for unknown id '{idNode.ToJsonString()}'");
            }

            return;
        }

        if (hasMethod && idNode != null)
        {
            if (_options != null)
            {
                OnTransportClosed("Server requested an unadvertised client capability. The CLI does not service sampling, roots or elicitation requests.");
                return;
            }
            // Server-initiated request (sampling/roots/elicitation) — politely decline.
            var method = message["method"]?.GetValue<string>() ?? "unknown";
            AutomatonDebug.Log($"[MCP][McpClient.OnMessageReceived] '{_serverName}' requested unsupported '{method}'; replying method-not-found");
            var errorReply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Method '{method}' is not supported by this client."
                }
            };
            _ = Task.Run(async () =>
            {
                try
                {
                    await _transport.SendAsync(errorReply, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogWarning($"[MCP][McpClient.OnMessageReceived] Failed to send method-not-found reply: {ex.Message}");
                }
            });
            return;
        }

        // Notification from the server (logging, progress, list-changed) — log and move on.
        var notificationMethod = message["method"]?.GetValue<string>() ?? "unknown";
        AutomatonDebug.Log($"[MCP][McpClient.OnMessageReceived] '{_serverName}' notification: {notificationMethod}");
    }

    private static bool TryGetRequestId(JsonNode idNode, out long requestId)
    {
        requestId = 0;
        try
        {
            if (idNode is JsonValue value)
            {
                if (value.TryGetValue<long>(out var numeric))
                {
                    requestId = numeric;
                    return true;
                }

                if (value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed))
                {
                    requestId = parsed;
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // Fall through to false.
        }

        return false;
    }

    private void OnTransportClosed(string reason)
    {
        _closedReason = reason;

        foreach (var pending in _pendingRequests)
        {
            pending.Value.TrySetException(
                new InvalidOperationException($"MCP server '{_serverName}' connection closed: {reason}"));
        }

        ConnectionClosed?.Invoke(reason);
    }

    private void EnsureInitialized()
    {
        ThrowIfClosed();
        if (!_initialized)
        {
            throw new InvalidOperationException($"MCP client for '{_serverName}' has not completed initialization.");
        }
    }

    private void ThrowIfClosed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(McpClient));
        }

        var closedReason = _closedReason;
        if (closedReason != null)
        {
            throw new InvalidOperationException($"MCP server '{_serverName}' connection closed: {closedReason}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][McpClient.DisposeAsync] Disposing client for '{_serverName}'");

        _transport.MessageReceived -= OnMessageReceived;
        _transport.Closed -= OnTransportClosed;
        await _transport.DisposeAsync().ConfigureAwait(false);

        foreach (var pending in _pendingRequests)
        {
            pending.Value.TrySetCanceled();
        }
        _pendingRequests.Clear();
    }
}
