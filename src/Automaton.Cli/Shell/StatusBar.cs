using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>
/// The shell's bottom status bar (spec §3.1: "Status bar at bottom"). Replaces
/// the old top-of-screen <c>_statusLabel</c>; the chat page publishes status
/// text through <c>ChatPage.StatusChanged</c>.
/// </summary>
internal sealed class StatusBar : View
{
    private readonly Label _label;

    public StatusBar()
    {
        _label = new Label("Ready")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            ColorScheme = Colors.Menu
        };
        Add(_label);
        CanFocus = false;
    }

    /// <summary>Updates the status text.</summary>
    public void SetStatus(string text)
    {
        _label.Text = text;
        _label.SetNeedsDisplay();
        SetNeedsDisplay();
    }
}
