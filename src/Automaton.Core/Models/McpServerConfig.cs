using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

/// <summary>
/// Configuration for a single MCP (Model Context Protocol) server the app connects to.
/// Persisted inside <see cref="AppConfig"/> (config.json) and edited from the Settings UI —
/// users never need to touch the file by hand.
/// </summary>
public class McpServerConfig
{
    /// <summary>Stdio transport: the server is launched as a child process.</summary>
    public const string TransportStdio = "stdio";

    /// <summary>Streamable HTTP transport: the server is reached over HTTP(S).</summary>
    public const string TransportHttp = "http";

    /// <summary>WebSocket transport: the server is reached over ws:// or wss://.</summary>
    public const string TransportWebSocket = "ws";

    /// <summary>Display name; also used to derive tool id prefixes (e.g. mcp_github_*).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Transport type: "stdio" or "http".</summary>
    [JsonPropertyName("transport")]
    public string Transport { get; set; } = TransportStdio;

    /// <summary>Executable to launch for stdio servers (e.g. "npx", "uvx", "node", "python").</summary>
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    /// <summary>Command-line arguments for stdio servers, as a single string (quotes supported).</summary>
    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }

    /// <summary>Optional working directory for stdio servers.</summary>
    [JsonPropertyName("workingDirectory")]
    public string? WorkingDirectory { get; set; }

    /// <summary>Extra environment variables for stdio servers.</summary>
    [JsonPropertyName("environment")]
    public Dictionary<string, string> Environment { get; set; } = new();

    /// <summary>Endpoint URL for http servers (e.g. "https://example.com/mcp").</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>Extra HTTP headers for http servers (e.g. Authorization).</summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; set; } = new();

    /// <summary>Whether the server is started and its tools exposed to the model.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Per-call timeout in seconds for tools/call requests. 0 uses the default (120s).</summary>
    [JsonPropertyName("toolTimeoutSeconds")]
    public int ToolTimeoutSeconds { get; set; }

    /// <summary>
    /// Returns a copy of this configuration. Used by the settings UI so edits are not
    /// visible to the live connection manager until saved.
    /// </summary>
    public McpServerConfig Clone()
    {
        return new McpServerConfig
        {
            Name = Name,
            Transport = Transport,
            Command = Command,
            Arguments = Arguments,
            WorkingDirectory = WorkingDirectory,
            Environment = new Dictionary<string, string>(Environment),
            Url = Url,
            Headers = new Dictionary<string, string>(Headers),
            Enabled = Enabled,
            ToolTimeoutSeconds = ToolTimeoutSeconds
        };
    }
}
