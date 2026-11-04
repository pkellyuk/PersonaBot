using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Mcp.Client;
using Automaton.Mcp.Integration;
using Automaton.Mcp.Transport;

namespace Automaton.Cli.Services;

internal sealed record CliMcpStatus(string Name, string State, IReadOnlyList<string> Tools, string? Protocol = null, string? ServerInfo = null, string? Error = null);

/// <summary>CLI-owned connections. No automatic startup, retries, tool replacement or peer configuration.</summary>
internal sealed class CliMcpHost(IToolRegistry registry, Func<McpServerConfig, IMcpTransport>? transportFactory = null, bool exposeTools = true) : IAsyncDisposable
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CliMcpStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    internal const int MaximumMessageCharacters = 8 * 1024 * 1024;

    private sealed class Session(McpServerConfig config, McpClient client)
    {
        internal readonly McpServerConfig Config = config;
        internal readonly McpClient Client = client;
        internal readonly SemaphoreSlim Calls = new(1, 1);
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly List<ITool> Tools = [];
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Monitor = Task.CompletedTask;
        internal volatile bool Connected;
        internal string? Error;
    }

    internal IReadOnlyList<CliMcpStatus> Statuses()
    {
        lock (_sync) return _statuses.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(status =>
            _sessions.TryGetValue(status.Name, out var session) && session.Error != null ? status with { State = "unavailable", Tools = [], Error = "Connection closed; reconnect explicitly. In-flight work was not replayed." } : status).ToList();
    }

    internal async Task<CliMcpStatus> ConnectAsync(McpServerConfig requested, CancellationToken token, TimeSpan? timeout = null)
    {
        var config = CliMcpConfiguration.Validate(requested);
        if (!config.Enabled) throw new InvalidOperationException("The MCP server is disabled. Enable it before connecting.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        stop.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        await _changes.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.ContainsKey(config.Name)) throw new InvalidOperationException("The MCP server is already connected or unavailable. Disconnect/reconnect it explicitly.");
            var transport = transportFactory?.Invoke(config) ?? CreateTransport(config);
            var client = new McpClient(transport, config.Name, new McpClientOptions());
            var session = new Session(config, client);
            client.ConnectionClosed += reason => { session.Error = reason; session.Connected = false; session.Lifetime.Cancel(); session.Closed.TrySetResult(); };
            try
            {
                await client.InitializeAsync(stop.Token).ConfigureAwait(false);
                var tools = await client.ListToolsAsync(stop.Token).ConfigureAwait(false);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name) || tool.Name.Length > 256 || tool.Description.Length > 16384) throw new InvalidDataException("MCP advertised oversized tool metadata.");
                    var id = McpConnectionManager.BuildToolId(config.Name, tool.Name);
                    if (!ids.Add(id) || exposeTools && await registry.GetToolAsync(id).ConfigureAwait(false) != null)
                        throw new InvalidDataException($"MCP tool id collision: '{id}'. Rename the server or remove the conflicting tool before connecting.");
                    var adapter = new CliMcpTool(this, session, tool, id);
                    session.Tools.Add(registry is CliToolRegistry owned ? owned.Prepare(adapter) : CliBudgetedTool.Wrap(adapter));
                }
                // Validate the complete set before exposing any tool.
                session.Lifetime.Token.ThrowIfCancellationRequested();
                if (exposeTools) foreach (var tool in session.Tools) await registry.RegisterAsync(tool).ConfigureAwait(false);
                session.Connected = session.Error == null;
                var status = new CliMcpStatus(config.Name, "connected", session.Tools.Select(tool => tool.Id).ToList(), client.NegotiatedProtocolVersion, client.ServerInfo);
                lock (_sync) { _sessions[config.Name] = session; _statuses[config.Name] = status; }
                session.Monitor = ObserveClosedAsync(session);
                return status;
            }
            catch (Exception ex)
            {
                session.Connected = false;
                try
                {
                    foreach (var tool in session.Tools)
                        if (ReferenceEquals(await registry.GetToolAsync(tool.Id).ConfigureAwait(false), tool)) await registry.UnregisterAsync(tool.Id).ConfigureAwait(false);
                }
                finally { await client.DisposeAsync().ConfigureAwait(false); }
                lock (_sync) _statuses[config.Name] = new(config.Name, "unavailable", [], Error: PublicError(ex));
                if (token.IsCancellationRequested || _lifetime.IsCancellationRequested) throw new OperationCanceledException(token.IsCancellationRequested ? token : _lifetime.Token);
                if (stop.IsCancellationRequested) throw new TimeoutException("MCP connection/discovery timed out.");
                if (ex is InvalidDataException && ex.Message.StartsWith("MCP tool id collision:", StringComparison.Ordinal)) throw;
                throw new InvalidOperationException(PublicError(ex));
            }
        }
        finally { _changes.Release(); }
    }

    internal async Task DisconnectAsync(string name, CancellationToken token)
    {
        await _changes.WaitAsync(token).ConfigureAwait(false);
        try { await StopLockedAsync(name).ConfigureAwait(false); }
        finally { _changes.Release(); }
    }

    private async Task StopLockedAsync(string name)
    {
        Session? session;
        lock (_sync) { _sessions.Remove(name, out session); _statuses[name] = new(name, "disconnected", []); }
        if (session == null) return;
        session.Connected = false; session.Lifetime.Cancel();
        session.Closed.TrySetResult();
        await session.Calls.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                foreach (var tool in session.Tools)
                    if (ReferenceEquals(await registry.GetToolAsync(tool.Id).ConfigureAwait(false), tool)) await registry.UnregisterAsync(tool.Id).ConfigureAwait(false);
            }
            finally { await session.Client.DisposeAsync().ConfigureAwait(false); }
        }
        finally { session.Calls.Release(); await session.Monitor.ConfigureAwait(false); }
    }

    private async Task ObserveClosedAsync(Session session)
    {
        await session.Closed.Task.ConfigureAwait(false);
        await session.Calls.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                foreach (var tool in session.Tools)
                    if (ReferenceEquals(await registry.GetToolAsync(tool.Id).ConfigureAwait(false), tool)) await registry.UnregisterAsync(tool.Id).ConfigureAwait(false);
            }
            finally { await session.Client.DisposeAsync().ConfigureAwait(false); }
        }
        finally { session.Calls.Release(); }
    }

    private static IMcpTransport CreateTransport(McpServerConfig config) => config.Transport switch
    {
        "http" => new HttpTransport(config.Url!, config.Headers, config.Name, MaximumMessageCharacters),
        "ws" => new WebSocketTransport(config.Url!, config.Headers, config.Name, MaximumMessageCharacters),
        _ => new StdioTransport(config.Command!, CliMcpConfiguration.Arguments(config.Arguments ?? ""), config.WorkingDirectory ?? Environment.CurrentDirectory, config.Environment, config.Name, MaximumMessageCharacters)
    };

    private static string PublicError(Exception ex) => ex switch
    {
        TimeoutException or OperationCanceledException => "MCP operation timed out or was cancelled. No call was replayed.",
        NotSupportedException => "The MCP server requires an unsupported protocol or client capability.",
        McpHttpException http => $"MCP endpoint returned HTTP {http.StatusCode}.",
        InvalidDataException invalid when invalid.Message.StartsWith("MCP tool id collision:", StringComparison.Ordinal) => invalid.Message,
        _ => "MCP connection or protocol failed. Check the server configuration and reconnect explicitly. No call was replayed."
    };

    private sealed class CliMcpTool(CliMcpHost owner, Session session, McpToolInfo tool, string id) : ITool
    {
        public string Id => id;
        public string Description => $"[{session.Config.Name} MCP] {tool.Description}";
        public JsonSchema Parameters { get; } = new() { Description = tool.Description, RawSchema = tool.InputSchema };
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!session.Connected || session.Error != null) throw new InvalidOperationException("MCP server is unavailable. Reconnect explicitly; uncertain work was not replayed.");
            if (args.Length > 1_000_000) throw new ArgumentException("MCP tool arguments exceed the CLI character limit.");
            var preview = ArgumentsPreview(args);
            if (context.AskPermissionCallback == null) throw new UnauthorizedAccessException("MCP tools require an explicit foreground permission policy.");
            await context.AskPermissionCallback(new PermissionRequest { Permission = "mcp", Patterns = [id, "Arguments: " + preview], Metadata = new() { ["server"] = session.Config.Name, ["tool"] = tool.Name } }).ConfigureAwait(false);
            context.CancellationToken.ThrowIfCancellationRequested();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, session.Lifetime.Token, owner._lifetime.Token);
            var timeout = TimeSpan.FromSeconds(session.Config.ToolTimeoutSeconds == 0 ? 120 : session.Config.ToolTimeoutSeconds);
            stop.CancelAfter(timeout);
            await session.Calls.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                if (!session.Connected) throw new InvalidOperationException("MCP server disconnected before the call. No input was sent.");
                var result = await session.Client.CallToolAsync(tool.Name, args, timeout, stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (result.IsError) throw new ToolError(string.IsNullOrWhiteSpace(result.Text) ? "MCP tool reported an error." : result.Text);
                return new ToolResult { Title = $"{session.Config.Name}: {tool.Name}", Output = result.Text,
                    Attachments = McpContent.ToAttachments(result.Images, tool.Name),
                    Metadata = new() { ["mcpServer"] = session.Config.Name, ["mcpTool"] = tool.Name } };
            }
            catch (Exception ex) when (ex is not ToolError)
            {
                var timedOut = ex is TimeoutException || stop.IsCancellationRequested && !session.Lifetime.IsCancellationRequested && !owner._lifetime.IsCancellationRequested;
                session.Error = "Call outcome is uncertain"; session.Connected = false; session.Lifetime.Cancel();
                session.Closed.TrySetResult();
                if (context.CancellationToken.IsCancellationRequested) throw new OperationCanceledException(context.CancellationToken);
                if (owner._lifetime.IsCancellationRequested) throw new OperationCanceledException(owner._lifetime.Token);
                if (timedOut) throw new TimeoutException("MCP tool call timed out. Its outcome is uncertain; inspect before reconnecting/retrying.");
                if (ex is ArgumentException or NotSupportedException) throw;
                throw new IOException("MCP tool call failed. Its outcome may be uncertain; reconnect explicitly and inspect before retrying.", ex);
            }
            finally { session.Calls.Release(); }
        }
    }

    private sealed class ToolError(string message) : InvalidOperationException(message);

    private static string ArgumentsPreview(string args)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("MCP tool arguments must be a JSON object.");
        var count = 0;
        var preview = JsonSerializer.Serialize(Preview(document.RootElement, 0));
        return preview.Length <= 4000 ? preview : preview[..4000] + "…";

        object? Preview(JsonElement value, int depth)
        {
            if (++count > 128 || depth > 4) return "[truncated]";
            if (value.ValueKind == JsonValueKind.Object)
                return value.EnumerateObject().Take(16).ToDictionary(property => property.Name,
                    property => new[] { "password", "secret", "token", "authorization", "api_key", "base64" }.Any(word => property.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                        ? (object?)"[redacted]" : Preview(property.Value, depth + 1));
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Take(8).Select(item => Preview(item, depth + 1)).ToArray();
            if (value.ValueKind == JsonValueKind.String) { var text = value.GetString()!; return text.Length <= 256 ? text : text[..256] + "…"; }
            return value.Clone();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        _lifetime.Cancel();
        await _changes.WaitAsync().ConfigureAwait(false);
        var failures = new List<Exception>();
        try
        {
            List<string> names; lock (_sync) names = _sessions.Keys.ToList();
            foreach (var name in names)
                try { await StopLockedAsync(name).ConfigureAwait(false); }
                catch (Exception ex) { failures.Add(ex); }
        }
        finally { _changes.Release(); }
        if (failures.Count > 0) throw new AggregateException("MCP shutdown encountered cleanup errors after stopping every owned session.", failures);
    }
}
