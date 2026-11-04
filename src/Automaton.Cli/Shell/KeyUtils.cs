using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>
/// Shared key-matching helpers used by both the shell's top-level key routing
/// and the chat page's input handling.
/// </summary>
internal static class KeyUtils
{
    /// <summary>Terminal Tab can arrive as Ctrl+I; reverse Tab can carry Shift.</summary>
    public static bool TryGetTabDirection(KeyEvent keyEvent, out bool backwards)
    {
        backwards = MatchesSpecialKey(keyEvent, Key.BackTab) ||
            MatchesSpecialKey(keyEvent, Key.BackTab, requireShift: true) ||
            MatchesSpecialKey(keyEvent, Key.Tab, requireShift: true);
        return backwards || MatchesSpecialKey(keyEvent, Key.Tab) ||
            MatchesSpecialKey(keyEvent, Key.I, requireCtrl: true);
    }

    /// <summary>
    /// True when <paramref name="keyEvent"/> is exactly <paramref name="expectedKey"/>
    /// with the requested modifier state (modifier bits are normalized out before
    /// comparing the key itself).
    /// </summary>
    public static bool MatchesSpecialKey(
        KeyEvent keyEvent,
        Key expectedKey,
        bool requireCtrl = false,
        bool requireShift = false,
        bool requireAlt = false)
    {
        var keyValue = (uint)keyEvent.Key;
        var normalizedKey = (Key)(keyValue & ~((uint)Key.CtrlMask | (uint)Key.ShiftMask | (uint)Key.AltMask));
        if (normalizedKey != expectedKey)
        {
            return false;
        }

        var hasCtrl = keyEvent.IsCtrl || (keyValue & (uint)Key.CtrlMask) != 0;
        var hasShift = keyEvent.IsShift || (keyValue & (uint)Key.ShiftMask) != 0;
        var hasAlt = keyEvent.IsAlt || (keyValue & (uint)Key.AltMask) != 0;

        return hasCtrl == requireCtrl &&
               hasShift == requireShift &&
               hasAlt == requireAlt;
    }
}
