using System.Text.Json.Nodes;

namespace Automaton.Mcp.Client;

/// <summary>Opt-in bounded, dual-era behavior. Existing consumers keep their legacy defaults.</summary>
public sealed class McpClientOptions
{
    public int MaximumTools { get; init; } = 256;
    public int MaximumListPages { get; init; } = 16;
    public TimeSpan DiscoveryTimeout { get; init; } = TimeSpan.FromSeconds(3);
}

public sealed class McpRequestException(long code, string message, JsonObject? data) : InvalidOperationException(message)
{
    public long Code { get; } = code;
    public JsonObject? DataObject { get; } = data;
}
