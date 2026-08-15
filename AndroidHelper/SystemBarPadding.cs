using System;
using Android.OS;
using Android.Views;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Keeps the screen clear of the system bars and of the keyboard.
///
/// The keyboard is included deliberately. Edge-to-edge windows no longer get resized
/// for the soft keyboard by <c>adjustResize</c> alone on recent Android; padding the
/// bottom by the IME inset is what lifts the composer and its buttons back above it.
/// </summary>
internal sealed class SystemBarPadding : Java.Lang.Object, View.IOnApplyWindowInsetsListener
{
    private readonly int _padding;

    /// <param name="padding">The screen's own padding, which the insets are added to.</param>
    public SystemBarPadding(int padding)
    {
        _padding = padding;
    }

    public WindowInsets? OnApplyWindowInsets(View? view, WindowInsets? insets)
    {
        if (view == null || insets == null)
        {
            AutomatonDebug.LogWarning("SystemBarPadding: nothing to apply");
            return insets;
        }

        int left;
        int top;
        int right;
        int bottom;

        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars());
            var keyboard = insets.GetInsets(WindowInsets.Type.Ime());

            left = bars.Left;
            top = bars.Top;
            right = bars.Right;

            // The keyboard and the navigation bar occupy the same edge, so the deeper
            // of the two is the one to clear - adding them would leave a gap.
            bottom = Math.Max(bars.Bottom, keyboard.Bottom);
        }
        else
        {
#pragma warning disable CA1422, CS0618
            left = insets.SystemWindowInsetLeft;
            top = insets.SystemWindowInsetTop;
            right = insets.SystemWindowInsetRight;
            bottom = insets.SystemWindowInsetBottom;
#pragma warning restore CA1422, CS0618
        }

        AutomatonDebug.Log($"SystemBarPadding: top={top}, bottom={bottom}, left={left}, right={right}");
        view.SetPadding(_padding + left, _padding + top, _padding + right, _padding + bottom);

        return insets;
    }

}
