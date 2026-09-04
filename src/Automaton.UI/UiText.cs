using System.Reflection;

namespace Automaton.UI;

public static class UiText
{
    public const string AppTitle = "Automaton";
    /// <summary>
    /// The commit this build came from, rather than a version nobody remembers to
    /// bump. The SDK already stamps AssemblyInformationalVersion as
    /// "0.7.0+&lt;full sha&gt;" from the repo at build time, so there is nothing to
    /// maintain by hand - this only has to read it back.
    /// </summary>
    /// <remarks>
    /// static readonly rather than const: a const is baked in at compile time and
    /// x:Static binds to either, but only a field can be computed at startup.
    ///
    /// The sha is HEAD when the build ran. It says nothing about uncommitted
    /// changes, so a build made from a dirty tree still reports the last commit.
    /// </remarks>
    public static readonly string AppVersion = BuildShortCommit();

    /// <summary>Full "0.7.0+sha" string, shown on hover.</summary>
    public static readonly string AppVersionDetail = BuildInformationalVersion();

    private static string BuildInformationalVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(UiText).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString(3) ?? "unknown"
            : informational;
    }

    private static string BuildShortCommit()
    {
        var informational = BuildInformationalVersion();

        // "0.7.0+5513a9ac0dc1..." - everything after '+' is the commit. A build
        // outside a repo has no '+' at all, so fall back to the plain version.
        var plus = informational.IndexOf('+');
        if (plus < 0 || plus == informational.Length - 1)
        {
            return "v" + informational;
        }

        var sha = informational[(plus + 1)..];
        return sha.Length > 7 ? sha[..7] : sha;
    }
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
