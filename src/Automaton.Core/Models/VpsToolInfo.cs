namespace Automaton.Core.Models;

/// <summary>The vps tool's id, and whether chats are offered the VPS (Settings, <see cref="VpsConfig.Enabled"/>).</summary>
public static class VpsToolInfo
{
    public const string ToolId = "vps";

    public static bool IsGatedTool(string? toolId) => string.Equals(toolId, ToolId, StringComparison.Ordinal);

    /// <summary>Offered unless switched off; a config from before the VPS existed has none, which means on.</summary>
    public static bool IsOffered(VpsConfig? config) => config?.Enabled ?? true;
}
