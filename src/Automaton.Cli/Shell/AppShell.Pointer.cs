using Automaton.Cli.Pages;
using Terminal.Gui;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

internal sealed partial class AppShell
{
    // Match key-routing priority. These overlays share the shell's Toplevel,
    // so Terminal.Gui's nested-run modal dispatch does not isolate them.
    private View? ForegroundModalView => Chat.ForegroundModalView ?? _navigationMenu ??
        _treePane?.ActionsMenuView ?? (_helpDialog?.Visible == true ? _helpDialog :
            (_contentHost?.Current as ListPageBase)?.ForegroundModalView);

    private void OnRootMouseEvent(MouseEvent mouse)
    {
        if (mouse.Handled || _disposed || _top == null || !ReferenceEquals(Tui.Top, _top) ||
            Tui.Current != null && !ReferenceEquals(Tui.Current, _top)) return;

        var modal = ForegroundModalView;
        if (modal == null) return;
        var grab = Tui.MouseGrabView;
        if (grab != null && IsWithinForegroundModal(grab, modal) && !IsWithinForegroundModal(mouse.View, modal))
        {
            // Finish a modal text-selection/scrollbar drag outside its bounds,
            // without the toolkit falling through to the background target
            // when the captured widget returns false.
            mouse.Handled = true;
            var point = grab.ScreenToView(mouse.X, mouse.Y);
            grab.OnMouseEvent(new MouseEvent
            {
                X = point.X, Y = point.Y, Flags = mouse.Flags, View = grab,
                OfX = mouse.X - point.X, OfY = mouse.Y - point.Y
            });
            return;
        }
        if (IsWithinForegroundModal(mouse.View, modal) && (grab == null || IsWithinForegroundModal(grab, modal))) return;

        // RootMouseEvent runs before focus, hover, wheel and captured drag
        // dispatch. Block the whole event, including release/double clicks.
        mouse.Handled = true;
        if (grab != null && !IsWithinForegroundModal(grab, modal)) Tui.UngrabMouse();
        if (!IsWithinForegroundModal(_top.MostFocused, modal)) modal.SetFocus();
    }

    private bool IsWithinForegroundModal(View? view, View ancestor)
    {
        if (_contentHost?.Current is ListPageBase page && ReferenceEquals(page.ForegroundModalView, ancestor))
            return page.ContainsForegroundModalView(view);
        for (; view != null; view = view.SuperView)
            if (ReferenceEquals(view, ancestor)) return true;
        return false;
    }
}
