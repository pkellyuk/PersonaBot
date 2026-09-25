namespace Automaton.Core.Models;

/// <summary>
/// The global permission override from Settings. It sits above each chat's own Perm setting:
/// <see cref="None"/> leaves every chat to decide, <see cref="Ask"/> makes every chat ask, and
/// <see cref="All"/> allows everything everywhere with no dialogs - including unattended runs
/// (calendar tasks, workers), which have nobody to ask.
/// </summary>
public static class PermissionOverride
{
    public const string None = "none";
    public const string Ask = "ask";
    public const string All = "all";

    /// <summary>The choices in the order Settings shows them.</summary>
    public static readonly IReadOnlyList<string> Choices = new[] { None, Ask, All };

    /// <summary>A stored value as one of the three; anything unknown is <see cref="None"/>.</summary>
    public static string Normalize(string? value)
    {
        var trimmed = value?.Trim().ToLowerInvariant();
        return trimmed == Ask || trimmed == All ? trimmed : None;
    }

    /// <summary>
    /// Whether a permission request is allowed without asking: the override first, then the
    /// chat's own full-permission flag.
    /// </summary>
    public static bool AllowsWithoutAsking(string? overrideValue, bool chatIsFullPermission)
    {
        return Normalize(overrideValue) switch
        {
            All => true,
            Ask => false,
            _ => chatIsFullPermission
        };
    }
}
