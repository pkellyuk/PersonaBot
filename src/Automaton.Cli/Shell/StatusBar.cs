using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>
/// The shell's bottom status bar (spec §3.1: "Status bar at bottom"). Replaces
/// the old top-of-screen <c>_statusLabel</c>; the chat page publishes status
/// text through <c>ChatPage.StatusChanged</c>.
/// </summary>
internal sealed class StatusBar : View
{
    private readonly Button _permissionButton;
    private readonly Button _automationButton;
    private readonly Label _label;

    public event Action? PermissionToggleRequested;
    public event Action? AutomationToggleRequested;

    public StatusBar()
    {
        _permissionButton = new Button("Perm: ASK")
        {
            X = 0,
            Y = 0,
            Width = 13,
            Height = 1,
            ColorScheme = Colors.Menu
        };
        _permissionButton.Clicked += () => PermissionToggleRequested?.Invoke();

        _automationButton = new Button("Auto: OFF")
        {
            X = Pos.Right(_permissionButton),
            Y = 0,
            Width = 13,
            Height = 1,
            ColorScheme = Colors.Menu
        };
        _automationButton.Clicked += () => AutomationToggleRequested?.Invoke();

        _label = new Label("Ready")
        {
            X = Pos.Right(_automationButton) + 1,
            Y = 0,
            Width = Dim.Fill(),
            ColorScheme = Colors.Menu
        };
        Add(_permissionButton, _automationButton, _label);
        CanFocus = false;
    }

    /// <summary>Updates the status text.</summary>
    public void SetStatus(string text)
    {
        _label.Text = text;
        _label.SetNeedsDisplay();
        SetNeedsDisplay();
    }

    public void SetModes(bool fullPermission, bool automationEnabled)
    {
        _permissionButton.Text = fullPermission ? "Perm: FULL" : "Perm: ASK";
        _automationButton.Text = automationEnabled ? "Auto: ON" : "Auto: OFF";
        SetNeedsDisplay();
    }
}
