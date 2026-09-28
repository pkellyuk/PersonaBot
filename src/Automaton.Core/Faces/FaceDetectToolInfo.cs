using Automaton.Core.Models;

namespace Automaton.Core.Faces;

/// <summary>The face_detect tool's id, and whether a chat is offered it.</summary>
public static class FaceDetectToolInfo
{
    public const string ToolId = "face_detect";

    /// <summary>Only offered once "Offer to chats" is ticked on the Faces tab, as music and images are.</summary>
    public static bool IsGatedTool(string? toolId) => string.Equals(toolId, ToolId, StringComparison.Ordinal);

    public static bool IsOffered(FaceDetectConfig? config) => config?.Enabled == true;
}
