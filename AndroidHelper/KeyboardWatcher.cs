using System;
using Android.Graphics;
using Android.Views;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Reports whether the soft keyboard is on screen.
///
/// Android has no direct way to ask this, and the two indirect ways each only work
/// sometimes:
///
///  · The IME window inset is only reported when the window is laid out edge to edge.
///    A window that <c>adjustResize</c> has already shrunk to fit above the keyboard
///    reports an inset of zero, because from its point of view the keyboard is outside
///    it. Phones running Android 15 with a recent target SDK are edge to edge; the
///    emulator, on the same API level, was not - so the same build behaved differently
///    on each.
///  · The composer's focus is only a correlate. Focus survives the keyboard being
///    dismissed by a gesture or by another window, which left the screen folded into
///    typing mode with no keyboard anywhere on it.
///
/// What does hold in every case is that something is covering the bottom of the window.
/// Comparing the visible frame against the whole window is the one signal that does not
/// care which of the two layout modes is in force.
/// </summary>
internal sealed class KeyboardWatcher : Java.Lang.Object, ViewTreeObserver.IOnGlobalLayoutListener
{
    /// <summary>
    /// How much of the window has to be covered before it counts as a keyboard. Well
    /// above a navigation bar or a status bar, well below any keyboard: the smallest
    /// keyboards are around a quarter of the screen.
    /// </summary>
    private const double CoveredFraction = 0.15;

    private readonly View _root;
    private readonly Action<bool> _changed;
    private readonly Rect _visible = new();

    private bool _wasUp;

    private KeyboardWatcher(View root, Action<bool> changed)
    {
        _root = root;
        _changed = changed;
    }

    /// <summary>
    /// Starts watching. Returns the watcher so the caller can stop it again; a listener
    /// left attached to a destroyed activity keeps the activity alive.
    /// </summary>
    public static KeyboardWatcher? Attach(View root, Action<bool> changed)
    {
        AutomatonDebug.LogInfo("KeyboardWatcher.Attach: Entry");

        if (root == null)
        {
            AutomatonDebug.LogError("KeyboardWatcher.Attach: root is null");
            return null;
        }

        if (changed == null)
        {
            AutomatonDebug.LogError("KeyboardWatcher.Attach: changed is null");
            return null;
        }

        var observer = root.ViewTreeObserver;
        if (observer == null || !observer.IsAlive)
        {
            AutomatonDebug.LogError("KeyboardWatcher.Attach: Exit - no live view tree observer");
            return null;
        }

        var watcher = new KeyboardWatcher(root, changed);
        observer.AddOnGlobalLayoutListener(watcher);

        AutomatonDebug.LogInfo("KeyboardWatcher.Attach: Exit - watching");
        return watcher;
    }

    public void Detach()
    {
        AutomatonDebug.LogInfo("KeyboardWatcher.Detach: Entry");

        var observer = _root.ViewTreeObserver;
        if (observer == null || !observer.IsAlive)
        {
            AutomatonDebug.LogWarning("KeyboardWatcher.Detach: Exit - observer already gone");
            return;
        }

        observer.RemoveOnGlobalLayoutListener(this);
        AutomatonDebug.LogInfo("KeyboardWatcher.Detach: Exit");
    }

    public void OnGlobalLayout()
    {
        var window = _root.RootView;
        if (window == null || window.Height <= 0)
        {
            return;
        }

        _root.GetWindowVisibleDisplayFrame(_visible);

        var covered = window.Height - _visible.Height();
        var isUp = covered > window.Height * CoveredFraction;

        // Fires on every layout pass, so only a genuine change is passed on.
        if (isUp == _wasUp)
        {
            return;
        }

        _wasUp = isUp;
        AutomatonDebug.LogInfo($"KeyboardWatcher.OnGlobalLayout: keyboard is {(isUp ? "up" : "down")} (covered {covered} of {window.Height})");
        _changed(isUp);
    }
}
