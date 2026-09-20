using System.Text.Json;

namespace Automaton.Mcp.Client;

/// <summary>
/// A tool advertised by an MCP server via tools/list.
/// </summary>
public class McpToolInfo
{
    /// <summary>Tool name as the server knows it (used in tools/call).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional human-readable title.</summary>
    public string? Title { get; set; }

    /// <summary>Tool description shown to the model.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Verbatim JSON schema for the tool's input.</summary>
    public JsonElement InputSchema { get; set; }
}

/// <summary>
/// Result of an MCP tools/call request, flattened to text for the tool pipeline.
/// </summary>
public class McpToolCallResult
{
    /// <summary>Concatenated text content blocks (plus placeholders for non-text blocks).</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Images the tool returned. The chat format cannot carry an image on a tool result, so
    /// these become attachments and travel as the synthetic user message that follows it.
    /// </summary>
    public IReadOnlyList<McpImageContent> Images { get; set; } = Array.Empty<McpImageContent>();

    /// <summary>True when the server flagged the result as an error.</summary>
    public bool IsError { get; set; }
}
