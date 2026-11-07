using System;
using System.Threading.Tasks;

namespace Automaton.Core.Services.GroupChat;

/// <summary>
/// The local MCP endpoint agent members connect to (MULTICHAT.md §6.1). Implemented by the
/// desktop head, which can listen; the page reads its state through this.
/// </summary>
public interface IGroupMcpEndpoint
{
    /// <summary>True while it is listening.</summary>
    bool IsRunning { get; }

    /// <summary>The address agents are given, such as <c>http://127.0.0.1:8766/mcp</c>.</summary>
    string Url { get; }

    /// <summary>Why it is not listening, when it should be; null otherwise.</summary>
    string? Error { get; }

    /// <summary>Its state changed.</summary>
    event Action? Changed;

    /// <summary>Stops it and starts it again from the current settings (or leaves it stopped when they say off).</summary>
    Task RestartAsync();
}
