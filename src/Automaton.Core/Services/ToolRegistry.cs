using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Services;

using Debug = AutomatonDebug;

/// <summary>
/// In-memory implementation of tool registry.
/// </summary>
public class ToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new();
    private readonly object _lock = new();

    /// <summary>
    /// Process-wide accessor for the singleton registry. Set on construction so receiver-side
    /// remote tool invocation (which has no DI scope) can resolve tools by id.
    /// </summary>
    public static ToolRegistry? Current { get; private set; }

    public ToolRegistry()
    {
        Current = this;
    }

    public async Task RegisterAsync(ITool tool)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.RegisterAsync] Registering tool: {tool.Id}");
        
        lock (_lock)
        {
            _tools[tool.Id] = tool;
        }
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.RegisterAsync] Tool registered successfully: {tool.Id}");
        await Task.CompletedTask;
    }

    public async Task<bool> UnregisterAsync(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, "[ToolRegistry.UnregisterAsync] Called with null/empty toolId");
            return false;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.UnregisterAsync] Unregistering tool: {toolId}");

        bool removed;
        lock (_lock)
        {
            removed = _tools.Remove(toolId);
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.UnregisterAsync] Tool {toolId} removed={removed}");
        return await Task.FromResult(removed);
    }

    public async Task<ITool?> GetToolAsync(string toolId)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolAsync] Looking up tool: {toolId}");
        
        ITool? tool;
        lock (_lock)
        {
            tool = _tools.TryGetValue(toolId, out var result) ? result : null;
        }
        
        if (tool != null)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolAsync] Tool found: {toolId}");
        }
        else
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, $"[ToolRegistry.GetToolAsync] Tool not found: {toolId}");
        }
        
        return await Task.FromResult(tool);
    }

    public async Task<List<string>> GetToolIdsAsync()
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolIdsAsync] Getting all tool IDs, count: {_tools.Count}");
        
        List<string> toolIds;
        lock (_lock)
        {
            toolIds = _tools.Keys.ToList();
        }
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolIdsAsync] Returning {toolIds.Count} tool IDs");
        return await Task.FromResult(toolIds);
    }

    public async Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolDefinitionsAsync] Getting tool definitions for model: {model.ModelId}");
        
        var definitions = new List<ToolDefinition>();
        var toolIds = await GetToolIdsAsync();
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolDefinitionsAsync] Found {toolIds.Count} tools");

        foreach (var toolId in toolIds)
        {
            var tool = await GetToolAsync(toolId);
            if (tool != null)
            {
                // Apply filtering based on model and agent configuration
                if (ShouldIncludeTool(tool, model, agent))
                {
                    definitions.Add(new ToolDefinition
                    {
                        Id = tool.Id,
                        Description = tool.Description,
                        Parameters = tool.Parameters
                    });
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolDefinitionsAsync] Added tool definition: {tool.Id}");
                }
                else
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolDefinitionsAsync] Filtered out tool: {toolId}");
                }
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.GetToolDefinitionsAsync] Returning {definitions.Count} tool definitions");
        return definitions;
    }

    private bool ShouldIncludeTool(ITool tool, AgentModel model, AgentInfo? agent)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.ShouldIncludeTool] Checking tool: {tool.Id} for model: {model.ModelId}");
        
        // Apply OpenCode-like filtering logic
        // For now, include all tools
        // TODO: Implement proper filtering based on model capabilities and agent permissions
        var shouldInclude = true;
        
        if (shouldInclude)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.ShouldIncludeTool] Including tool: {tool.Id}");
        }
        else
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ToolRegistry.ShouldIncludeTool] Filtering out tool: {tool.Id}");
        }
        
        return shouldInclude;
    }
}