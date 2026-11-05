namespace Automaton.UI;

public static class UiText
{
    public const string AppTitle = "Automaton";
    /// <summary>
    /// The build this app is: short commit plus commit date, e.g.
    /// "a8df8d3-2026-11-05". Automaton has no version numbers; the repository's
    /// Directory.Build.targets stamps this from git, Core's BuildInfo reads it.
    /// </summary>
    /// <remarks>
    /// static readonly rather than const: a const is baked in at compile time and
    /// x:Static binds to either, but only a field can be computed at startup.
    /// </remarks>
    public static readonly string AppBuildId = Automaton.Core.BuildInfo.Id;

    /// <summary>Full commit sha and date, shown on hover.</summary>
    public static readonly string AppBuildDetail = Automaton.Core.BuildInfo.Detail;
    public const string SettingsTitle = "Settings";
    public const string SaveChanges = "Save Changes";
    public const string ResetChanges = "Reset Changes";
    public const string ScrollDown = "\u2193";
    public const string ScrollUp = "\u2191";

    public const string SystemRole = "System";
    public const string ErrorRole = "Error";
    public const string ToolRole = "Tool";

    public const string ToolPrefix = "Tool";
    public const string ReasoningPrefix = "Reasoning";
    public const string RestoredConversationPrefix = "Restored conversation from ";

    public const string FilesPlaceholderTitle = "\U0001F4C1 Files";
    public const string FilesPlaceholderBody = "Workspace file browsing is not wired into this app view yet.";
    public const string ToolsPlaceholderTitle = "\U0001F6E0\uFE0F Tools";
    public const string ToolsPlaceholderBody = "Tool discovery and execution history still need a dedicated screen.";
}
