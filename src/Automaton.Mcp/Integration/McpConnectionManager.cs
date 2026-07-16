using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Mcp.Integration;

/// <summary>
/// Per-server status snapshot for the Settings UI.
/// </summary>
public class McpServerStatus
{
    public string Name { get; set; } = string.Empty;
    public bool IsConnected { get; set; }
    public int ToolCount { get; set; }
    public string? ServerInfo { get; set; }
    public string? Error { get; set; }
    public IReadOnlyList<string> ToolNames { get; set; } = Array.Empty<string>();
}

/// <summary>
/// Owns every live MCP server connection. Reads <see cref="AppConfig.McpServers"/>, starts
/// enabled servers, registers their tools in the <see cref="IToolRegistry"/> (ids like
/// mcp_github_create_issue) and keeps registrations in sync when settings change.
/// </summary>
public sealed class McpConnectionManager : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);

    private readonly IConfigService _configService;
    private readonly IToolRegistry _toolRegistry;
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly Dictionary<string, McpServerConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _registeredToolIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _connectionErrors = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Raised after ApplyConfigurationAsync finishes so UIs can refresh status.</summary>
    public event Action? StatusChanged;

    public McpConnectionManager(IConfigService configService, IToolRegistry toolRegistry)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
    }

    /// <summary>
    /// Brings live connections in line with the persisted configuration: starts newly
    /// enabled servers, restarts changed ones, stops removed/disabled ones. Individual
    /// server failures are recorded and do not abort the rest.
    /// </summary>
    public async Task ApplyConfigurationAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("[MCP][McpConnectionManager.ApplyConfigurationAsync] Entering");

        await _applyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = _configService.LoadOrCreateConfig();
            var desired = (config.McpServers ?? new List<McpServerConfig>())
                .Where(server => !string.IsNullOrWhiteSpace(server.Name))
                .GroupBy(server => server.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            AutomatonDebug.Log($"[MCP][McpConnectionManager.ApplyConfigurationAsync] Config has {desired.Count} server(s); {_connections.Count} currently connected");

            // Stop servers that were removed, disabled or reconfigured.
            foreach (var existingName in _connections.Keys.ToList())
            {
                desired.TryGetValue(existingName, out var wanted);
                var keep = wanted != null && wanted.Enabled && !HasConfigChanged(_connections[existingName].Config, wanted);
                if (!keep)
                {
                    await StopServerLockedAsync(existingName).ConfigureAwait(false);
                }
            }

            _connectionErrors.Clear();

            // Start servers that are enabled but not yet connected.
            foreach (var server in desired.Values)
            {
                if (!server.Enabled || _connections.ContainsKey(server.Name.Trim()))
                {
                    continue;
                }

                await StartServerLockedAsync(server, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _applyLock.Release();
        }

        AutomatonDebug.Log("[MCP][McpConnectionManager.ApplyConfigurationAsync] Exiting");
        StatusChanged?.Invoke();
    }

    private async Task StartServerLockedAsync(McpServerConfig server, CancellationToken cancellationToken)
    {
        var name = server.Name.Trim();
        AutomatonDebug.Log($"[MCP][McpConnectionManager.StartServerLockedAsync] Starting '{name}' ({server.Transport})");

        var connection = new McpServerConnection(server);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeout);
            await connection.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? $"Timed out after {ConnectTimeout.TotalSeconds:0}s while connecting."
                : ex.Message;
            AutomatonDebug.LogError($"[MCP][McpConnectionManager.StartServerLockedAsync] '{name}' failed to connect: {message}");
            _connectionErrors[name] = message;
            await connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        _connections[name] = connection;

        var registeredIds = new List<string>();
        foreach (var toolInfo in connection.Tools)
        {
            var toolId = BuildToolId(name, toolInfo.Name);
            var adapter = new McpToolAdapter(connection, toolInfo, toolId);
            await _toolRegistry.RegisterAsync(adapter).ConfigureAwait(false);
            registeredIds.Add(toolId);
        }

        _registeredToolIds[name] = registeredIds;
        AutomatonDebug.Log($"[MCP][McpConnectionManager.StartServerLockedAsync] '{name}' connected: {registeredIds.Count} tool(s) registered");
    }

    private async Task StopServerLockedAsync(string name)
    {
        AutomatonDebug.Log($"[MCP][McpConnectionManager.StopServerLockedAsync] Stopping '{name}'");

        if (_registeredToolIds.TryGetValue(name, out var toolIds))
        {
            foreach (var toolId in toolIds)
            {
                await _toolRegistry.UnregisterAsync(toolId).ConfigureAwait(false);
            }

            _registeredToolIds.Remove(name);
        }

        if (_connections.TryGetValue(name, out var connection))
        {
            _connections.Remove(name);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Connects to a server configuration without registering anything — used by the
    /// Settings "Test" button. Returns the discovered tools or the failure reason.
    /// </summary>
    public static async Task<McpServerStatus> TestServerAsync(McpServerConfig server, CancellationToken cancellationToken = default)
    {
        if (server == null)
        {
            throw new ArgumentNullException(nameof(server));
        }

        AutomatonDebug.Log($"[MCP][McpConnectionManager.TestServerAsync] Testing '{server.Name}' ({server.Transport})");

        var connection = new McpServerConnection(server);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectTimeout);
            await connection.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

            return new McpServerStatus
            {
                Name = server.Name,
                IsConnected = true,
                ToolCount = connection.Tools.Count,
                ServerInfo = connection.ServerInfo,
                ToolNames = connection.Tools.Select(tool => tool.Name).ToList()
            };
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? $"Timed out after {ConnectTimeout.TotalSeconds:0}s while connecting."
                : ex.Message;
            AutomatonDebug.LogWarning($"[MCP][McpConnectionManager.TestServerAsync] '{server.Name}' failed: {message}");
            return new McpServerStatus
            {
                Name = server.Name,
                IsConnected = false,
                Error = message
            };
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Current status of every configured server (connected or failed).
    /// </summary>
    public IReadOnlyList<McpServerStatus> GetStatuses()
    {
        var statuses = new List<McpServerStatus>();

        foreach (var pair in _connections)
        {
            statuses.Add(new McpServerStatus
            {
                Name = pair.Key,
                IsConnected = true,
                ToolCount = pair.Value.Tools.Count,
                ServerInfo = pair.Value.ServerInfo,
                ToolNames = pair.Value.Tools.Select(tool => tool.Name).ToList()
            });
        }

        foreach (var pair in _connectionErrors)
        {
            statuses.Add(new McpServerStatus
            {
                Name = pair.Key,
                IsConnected = false,
                Error = pair.Value
            });
        }

        return statuses;
    }

    private static bool HasConfigChanged(McpServerConfig current, McpServerConfig wanted)
    {
        return !string.Equals(current.Transport, wanted.Transport, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.Command ?? string.Empty, wanted.Command ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(current.Arguments ?? string.Empty, wanted.Arguments ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(current.WorkingDirectory ?? string.Empty, wanted.WorkingDirectory ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(current.Url ?? string.Empty, wanted.Url ?? string.Empty, StringComparison.Ordinal)
            || current.ToolTimeoutSeconds != wanted.ToolTimeoutSeconds
            || !DictionariesEqual(current.Environment, wanted.Environment)
            || !DictionariesEqual(current.Headers, wanted.Headers);
    }

    private static bool DictionariesEqual(Dictionary<string, string> left, Dictionary<string, string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || !string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Builds a model-safe tool id: mcp_{server}_{tool}, lowercased, restricted to
    /// [a-z0-9_-] and capped at 64 characters (OpenAI function-name limit).
    /// </summary>
    public static string BuildToolId(string serverName, string toolName)
    {
        var combined = $"mcp_{Sanitize(serverName)}_{Sanitize(toolName)}";
        return combined.Length <= 64 ? combined : combined[..64].TrimEnd('_', '-');
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unnamed";
        }

        var sanitized = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9_-]+", "_").Trim('_');
        return string.IsNullOrEmpty(sanitized) ? "unnamed" : sanitized;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log("[MCP][McpConnectionManager.DisposeAsync] Stopping all MCP servers");

        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var name in _connections.Keys.ToList())
            {
                await StopServerLockedAsync(name).ConfigureAwait(false);
            }
        }
        finally
        {
            _applyLock.Release();
        }

        _applyLock.Dispose();
    }
}
