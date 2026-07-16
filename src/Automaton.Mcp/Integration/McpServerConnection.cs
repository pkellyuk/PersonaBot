using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Mcp.Client;
using Automaton.Mcp.Transport;

namespace Automaton.Mcp.Integration;

/// <summary>
/// A live connection to one configured MCP server. Owns the client/transport pair and
/// transparently reconnects once if the server died between calls (common for stdio
/// servers that crash or are killed).
/// </summary>
public sealed class McpServerConnection : IAsyncDisposable
{
    private static readonly TimeSpan DefaultToolTimeout = TimeSpan.FromSeconds(120);

    private readonly McpServerConfig _config;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private McpClient? _client;
    private bool _disposed;

    public string Name => _config.Name;

    /// <summary>Snapshot of the config this connection was built from (for change detection).</summary>
    public McpServerConfig Config => _config;

    /// <summary>Tools discovered at connect time.</summary>
    public IReadOnlyList<McpToolInfo> Tools { get; private set; } = Array.Empty<McpToolInfo>();

    /// <summary>Server name/version string reported by the server.</summary>
    public string? ServerInfo { get; private set; }

    public McpServerConnection(McpServerConfig config)
    {
        _config = config?.Clone() ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Connects, initializes and lists tools. Throws with a descriptive message on failure.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][McpServerConnection.ConnectAsync] Entering for '{Name}'");

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ConnectLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _clientLock.Release();
        }

        AutomatonDebug.Log($"[MCP][McpServerConnection.ConnectAsync] Exiting for '{Name}': {Tools.Count} tool(s)");
    }

    private async Task ConnectLockedAsync(CancellationToken cancellationToken)
    {
        if (_client != null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        var transport = CreateTransport();
        var client = new McpClient(transport, Name);
        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Tools = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        ServerInfo = client.ServerInfo;
        _client = client;
    }

    private IMcpTransport CreateTransport()
    {
        if (string.Equals(_config.Transport, McpServerConfig.TransportHttp, StringComparison.OrdinalIgnoreCase))
        {
            return new HttpTransport(_config.Url ?? string.Empty, _config.Headers, Name);
        }

        if (string.Equals(_config.Transport, McpServerConfig.TransportWebSocket, StringComparison.OrdinalIgnoreCase))
        {
            return new WebSocketTransport(_config.Url ?? string.Empty, _config.Headers, Name);
        }

        var arguments = CommandLineSplitter.Split(_config.Arguments ?? string.Empty);
        return new StdioTransport(
            _config.Command ?? string.Empty,
            arguments,
            _config.WorkingDirectory,
            _config.Environment,
            Name);
    }

    /// <summary>
    /// Calls a tool, reconnecting once if the previous connection has died.
    /// </summary>
    public async Task<McpToolCallResult> CallToolAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(McpServerConnection));
        }

        var timeout = _config.ToolTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(_config.ToolTimeoutSeconds)
            : DefaultToolTimeout;

        var client = _client;
        if (client != null)
        {
            try
            {
                return await client.CallToolAsync(toolName, argumentsJson, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("connection closed", StringComparison.OrdinalIgnoreCase))
            {
                AutomatonDebug.LogWarning($"[MCP][McpServerConnection.CallToolAsync] '{Name}' connection lost; reconnecting once: {ex.Message}");
            }
        }

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Reconnect unless another caller already did so while we waited for the lock.
            if (_client == null || ReferenceEquals(_client, client))
            {
                await ConnectLockedAsync(cancellationToken).ConfigureAwait(false);
            }

            var reconnected = _client ?? throw new InvalidOperationException($"MCP server '{Name}' could not be reconnected.");
            return await reconnected.CallToolAsync(toolName, argumentsJson, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][McpServerConnection.DisposeAsync] Disposing '{Name}'");

        var client = _client;
        _client = null;
        if (client != null)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        _clientLock.Dispose();
    }
}

/// <summary>
/// Splits a command-line argument string into individual arguments, honouring
/// double and single quotes (e.g. -y "@modelcontextprotocol/server-filesystem" "C:\My Files").
/// </summary>
public static class CommandLineSplitter
{
    public static IReadOnlyList<string> Split(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return Array.Empty<string>();
        }

        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoteChar = '\0';

        foreach (var character in commandLine)
        {
            if (quoteChar != '\0')
            {
                if (character == quoteChar)
                {
                    quoteChar = '\0';
                }
                else
                {
                    current.Append(character);
                }

                continue;
            }

            if (character == '"' || character == '\'')
            {
                quoteChar = character;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            arguments.Add(current.ToString());
        }

        return arguments;
    }
}
