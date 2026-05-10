namespace Automaton.Core.Enums;

/// <summary>
/// Mode of operation for an agent.
/// </summary>
public enum AgentMode
{
    /// <summary>
    /// Subagent - can be spawned by primary agents for parallel work.
    /// </summary>
    Subagent,

    /// <summary>
    /// Primary agent - main agent that can spawn subagents.
    /// </summary>
    Primary,

    /// <summary>
    /// All-purpose agent that can be used in any context.
    /// </summary>
    All
}