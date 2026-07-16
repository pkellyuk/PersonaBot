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
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pendingRequests = new();

    private long _nextRequestId;
    private bool _initialized;
    private bool _disposed;
    private volatile string? _closedReason;

    /// <summary>Server name/version reported during initialize, for diagnostics.</summary>
    public string? ServerInfo { get; private set; }

    /// <summary>Raised when the underlying transport closes (process died, stream ended).</summary>
    public event Action<string>? ConnectionClosed;

    public McpClient(IMcpTransport transport, string serverName)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _serverName = string.IsNullOrWhiteSpace(serverName) ? "mcp-server" : serverName;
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

        var initializeParams = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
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

        do
        {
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
                }
            }

            cursor = result["nextCursor"]?.GetValue<string>();
        }
        while (!string.IsNullOrEmpty(cursor));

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
                arguments = JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject();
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

        var callResult = new McpToolCallResult
        {
            IsError = result["isError"]?.GetValue<bool>() ?? false,
            Text = FlattenContent(result)
        };

        AutomatonDebug.Log($"[MCP][McpClient.CallToolAsync] Exiting: tool='{toolName}', isError={callResult.IsError}, outputLength={callResult.Text.Length}");
        return callResult;
    }

    private static string FlattenContent(JsonObject result)
    {
        // Prefer structuredContent when the server supplies it and there is no text.
        var parts = new List<string>();

        if (result["content"] is JsonArray contentArray)
        {
            foreach (var node in contentArray)
            {
                if (node is not JsonObject block)
                {
                    continue;
                }

                var type = block["type"]?.GetValue<string>() ?? "text";
                switch (type)
                {
                    case "text":
                        parts.Add(block["text"]?.GetValue<string>() ?? string.Empty);
                        break;
                    case "image":
                        parts.Add($"[image: {block["mimeType"]?.GetValue<string>() ?? "unknown type"}]");
                        break;
                    case "audio":
                        parts.Add($"[audio: {block["mimeType"]?.GetValue<string>() ?? "unknown type"}]");
                        break;
                    case "resource_link":
                        parts.Add($"[resource link: {block["uri"]?.GetValue<string>() ?? "unknown"}]");
                        break;
                    case "resource":
                        var resource = block["resource"] as JsonObject;
                        var resourceText = resource?["text"]?.GetValue<string>();
                        parts.Add(resourceText ?? $"[resource: {resource?["uri"]?.GetValue<string>() ?? "unknown"}]");
                        break;
                    default:
                        parts.Add($"[{type} content]");
                        break;
                }
            }
        }

        var flattened = string.Join("\n", parts.Where(part => !string.IsNullOrEmpty(part)));
        if (!string.IsNullOrWhiteSpace(flattened))
        {
            return flattened;
        }

        if (result["structuredContent"] is JsonObject structured)
        {
            return structured.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        return flattened;
    }

    private async Task<JsonObject> SendRequestAsync(
        string method,
        JsonObject? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();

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

        try
        {
            await _transport.SendAsync(message, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await using var registration = timeoutCts.Token.Register(() =>
            {
                var reason = cancellationToken.IsCancellationRequested
                    ? "request was cancelled"
                    : $"request timed out after {timeout.TotalSeconds:0}s";
                completion.TrySetException(new TimeoutException($"MCP '{method}' on '{_serverName}': {reason}."));
            });

            var response = await completion.Task.ConfigureAwait(false);

            if (response["error"] is JsonObject error)
            {
                var code = error["code"]?.GetValue<long>() ?? 0;
                var errorMessage = error["message"]?.GetValue<string>() ?? "unknown error";
                throw new InvalidOperationException($"MCP '{method}' on '{_serverName}' failed ({code}): {errorMessage}");
            }

            return response["result"] as JsonObject ?? new JsonObject();
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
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
