using Automaton.Core.Models;

namespace Automaton.Core.Interfaces;

/// <summary>
/// Registry for managing available tools.
/// </summary>
public interface IToolRegistry
{
    /// <summary>
    /// Registers a tool with the registry.
    /// </summary>
    /// <param name="tool">Tool to register.</param>
    Task RegisterAsync(ITool tool);

    /// <summary>
    /// Removes a tool from the registry. No-op when the id is not registered.
    /// </summary>
    /// <param name="toolId">Tool identifier to remove.</param>
    /// <returns>True when a tool was removed.</returns>
    Task<bool> UnregisterAsync(string toolId);

    /// <summary>
    /// Gets a tool by its ID.
    /// </summary>
    /// <param name="toolId">Tool identifier.</param>
    /// <returns>The tool, or null if not found.</returns>
    Task<ITool?> GetToolAsync(string toolId);

    /// <summary>
    /// Gets all registered tool IDs.
    /// </summary>
    /// <returns>List of tool IDs.</returns>
    Task<List<string>> GetToolIdsAsync();

    /// <summary>
    /// Gets tool definitions for a specific AI model and agent.
    /// </summary>
    /// <param name="model">AI model configuration.</param>
    /// <param name="agent">Agent information (optional).</param>
    /// <returns>List of tool definitions with descriptions and schemas.</returns>
    Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null);
}

/// <summary>
/// Tool definition for AI model consumption.
/// </summary>
public class ToolDefinition
{
    /// <summary>
    /// Tool identifier.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Tool description.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// JSON schema for tool parameters.
    /// </summary>
    public JsonSchema Parameters { get; set; } = new();
}