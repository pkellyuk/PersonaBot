using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>
/// The Director's private tool registry. Holds only the queue-and-roster tools, and
/// is never the app's shared registry.
///
/// This is what makes "the Director never touches your code" structural rather than
/// merely instructed: there is no read, write, bash or grep in here for it to call,
/// so no prompt injection or model misbehaviour can reach them.
///
/// Deliberately a separate implementation rather than a second
/// <see cref="ToolRegistry"/>: that class assigns itself to the process-wide
/// <c>ToolRegistry.Current</c> in its constructor, which receiver-side remote tool
/// invocation depends on. Constructing one for the Director would silently repoint
/// that static at a registry containing nine tools and none of the real ones.
/// </summary>
public sealed class DirectorToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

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

    public Task<ITool?> GetToolAsync(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            return Task.FromResult<ITool?>(null);
        }

        lock (_lock)
        {
            return Task.FromResult(_tools.TryGetValue(toolId, out var tool) ? tool : null);
        }
    }

    public Task<List<string>> GetToolIdsAsync()
    {
        lock (_lock)
        {
            return Task.FromResult(_tools.Keys.ToList());
        }
    }

    public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null)
    {
        lock (_lock)
        {
            var definitions = _tools.Values
                .Select(tool => new ToolDefinition
                {
                    Id = tool.Id,
                    Description = tool.Description,
                    Parameters = tool.Parameters
                })
                .ToList();

            return Task.FromResult(definitions);
        }
    }
}
