using System;

namespace Automaton.Core.Services.GroupChat;

/// <summary>
/// Settings → Group chat was saved with a changed MCP setting. The desktop's MCP host listens and
/// restarts, so a new port or the on/off switch applies without restarting Automaton.
/// </summary>
public static class GroupChatSettingsEvents
{
    public static event Action? McpSettingsSaved;

    public static void RaiseMcpSettingsSaved()
    {
        AutomatonDebug.Log("[GROUPMCP] GroupChatSettingsEvents.RaiseMcpSettingsSaved");
        try
        {
            McpSettingsSaved?.Invoke();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPMCP] GroupChatSettingsEvents: a listener failed - {ex.GetType().Name}: {ex.Message}");
        }
    }
}
