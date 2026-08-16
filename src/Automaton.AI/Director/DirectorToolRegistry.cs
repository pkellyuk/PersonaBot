using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>
/// The Director's tool registry. Director-only queue-and-roster tools are held
/// locally. The app's shared registry is consulted only when full tool access is
/// explicitly enabled, preserving the historical behaviour as an opt-in.
///
/// Deliberately a separate implementation rather than a second
/// <see cref="ToolRegistry"/>: that class assigns itself to the process-wide
/// <c>ToolRegistry.Current</c> in its constructor, which receiver-side remote tool
/// invocation depends on. Constructing one for the Director would silently repoint
/// that static at a registry containing nine tools and none of the real ones.
/// </summary>
public sealed class DirectorToolRegistry : IToolRegistry
{
    private readonly IToolRegistry _sharedRegistry;
    private readonly bool _includeSharedTools;
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public DirectorToolRegistry(IToolRegistry sharedRegistry, bool includeSharedTools = false)
    {
        _sharedRegistry = sharedRegistry ?? throw new ArgumentNullException(nameof(sharedRegistry));
        _includeSharedTools = includeSharedTools;
    }

    public Task RegisterAsync(ITool tool)
    {
        if (tool == null)
        {
            AutomatonDebug.LogWarning("[DirectorToolRegistry] RegisterAsync called with null tool");
            return Task.CompletedTask;
        }

        lock (_lock)
        {
            _tools[tool.Id] = tool;
        }

        AutomatonDebug.Log($"[DirectorToolRegistry] Registered {tool.Id}");
        return Task.CompletedTask;
    }

    public Task<bool> UnregisterAsync(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            return Task.FromResult(false);
        }

        bool removed;
        lock (_lock)
        {
            removed = _tools.Remove(toolId);
        }

        return Task.FromResult(removed);
    }

    public async Task<ITool?> GetToolAsync(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            return null;
        }

        lock (_lock)
        {
            if (_tools.TryGetValue(toolId, out var tool))
            {
                return tool;
            }
        }

        return _includeSharedTools
            ? await _sharedRegistry.GetToolAsync(toolId).ConfigureAwait(false)
            : null;
    }

    public async Task<List<string>> GetToolIdsAsync()
    {
        List<string> localIds;
        lock (_lock)
        {
            localIds = _tools.Keys.ToList();
        }

        if (!_includeSharedTools)
        {
            return localIds;
        }

        var sharedIds = await _sharedRegistry.GetToolIdsAsync().ConfigureAwait(false);
        return sharedIds
            .Concat(localIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null)
    {
        List<ToolDefinition> localDefinitions;
        lock (_lock)
        {
            localDefinitions = _tools.Values
                .Select(tool => new ToolDefinition
                {
                    Id = tool.Id,
                    Description = tool.Description,
                    Parameters = tool.Parameters
                })
                .ToList();
        }

        if (!_includeSharedTools)
        {
            return localDefinitions;
        }

        var localIds = localDefinitions
            .Select(definition => definition.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sharedDefinitions = await _sharedRegistry
            .GetToolDefinitionsAsync(model, agent)
            .ConfigureAwait(false);

        return sharedDefinitions
            .Where(definition => !localIds.Contains(definition.Id))
            .Concat(localDefinitions)
            .ToList();
    }
}
