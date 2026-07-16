using System.Text.Json.Nodes;

namespace Automaton.Mcp.Transport;

/// <summary>
/// Bidirectional JSON-RPC message transport to an MCP server.
/// </summary>
public interface IMcpTransport : IAsyncDisposable
{
    /// <summary>Raised for every JSON-RPC message received from the server.</summary>
    event Action<JsonObject>? MessageReceived;

    /// <summary>Raised once when the transport dies (process exit, stream closed, fatal error).</summary>
    event Action<string>? Closed;

    /// <summary>Opens the transport (launches the process / validates the endpoint).</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Sends one JSON-RPC message to the server.</summary>
    Task SendAsync(JsonObject message, CancellationToken cancellationToken);
}
