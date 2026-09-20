using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Mcp.Client;

namespace Automaton.Mcp.Integration;

/// <summary>
/// Exposes one MCP server tool as an Automaton <see cref="ITool"/>. The MCP input schema
/// is passed through verbatim via <see cref="JsonSchema.RawSchema"/> and the raw JSON
/// arguments from the model are forwarded to tools/call untouched.
/// </summary>
public sealed class McpToolAdapter : ITool
{
    private readonly McpServerConnection _connection;
    private readonly McpToolInfo _toolInfo;

    public string Id { get; }
    public string Description { get; }
    public JsonSchema Parameters { get; }

    /// <summary>The MCP server this tool belongs to (used for cleanup on reconfigure).</summary>
    public string ServerName => _connection.Name;

    public McpToolAdapter(McpServerConnection connection, McpToolInfo toolInfo, string toolId)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _toolInfo = toolInfo ?? throw new ArgumentNullException(nameof(toolInfo));
        if (string.IsNullOrWhiteSpace(toolId))
        {
            throw new ArgumentException("Tool id must not be empty.", nameof(toolId));
        }

        Id = toolId;
        Description = BuildDescription(connection.Name, toolInfo);
        Parameters = new JsonSchema
        {
            Description = Description,
            RawSchema = toolInfo.InputSchema
        };
    }

    private static string BuildDescription(string serverName, McpToolInfo toolInfo)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(serverName).Append(" MCP] ");
        if (!string.IsNullOrWhiteSpace(toolInfo.Description))
        {
            builder.Append(toolInfo.Description);
        }
        else if (!string.IsNullOrWhiteSpace(toolInfo.Title))
        {
            builder.Append(toolInfo.Title);
        }
        else
        {
            builder.Append("Tool '").Append(toolInfo.Name).Append("' provided by the ").Append(serverName).Append(" MCP server.");
        }

        return builder.ToString();
    }

    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"[MCP][McpToolAdapter.ExecuteAsync] Entering: id={Id}, server={_connection.Name}, tool={_toolInfo.Name}");

        var result = await _connection
            .CallToolAsync(_toolInfo.Name, args ?? string.Empty, context.CancellationToken)
            .ConfigureAwait(false);

        if (result.IsError)
        {
            AutomatonDebug.LogWarning($"[MCP][McpToolAdapter.ExecuteAsync] Tool {Id} reported an error: {Truncate(result.Text, 300)}");
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(result.Text)
                    ? $"MCP tool '{_toolInfo.Name}' on server '{_connection.Name}' reported an error."
                    : result.Text);
        }

        // An image on a tool result cannot reach the model as text: it becomes an
        // attachment, which ToolImageMessages turns into the message that follows.
        var attachments = McpContent.ToAttachments(result.Images, _toolInfo.Name);
        AutomatonDebug.Log($"[MCP][McpToolAdapter.ExecuteAsync] Exiting: id={Id}, outputLength={result.Text.Length}, images={attachments.Count}");
        return new ToolResult
        {
            Title = $"{_connection.Name}: {_toolInfo.Name}",
            Output = result.Text,
            Attachments = attachments,
            Metadata = new Dictionary<string, object>
            {
                ["mcpServer"] = _connection.Name,
                ["mcpTool"] = _toolInfo.Name
            }
        };
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }
}
