using Avalonia.Controls;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly bool _machineTabs;
    private MachineLease? _machineLease;
    private bool _displayActive = true;
    private readonly SemaphoreSlim _displayWake = new(0, 1);

    public Machine? CurrentMachine => _machine;
    public string CurrentPersonaId => _persona.Id;
    public bool HasRunningMachine => _vm != null || _booting || _installing || _vmChanging;
    public string MachineState => _closing ? "Closing" : _booting ? "Starting" : _vm != null ? "Running" : "Stopped";
    public event Action? MachineStateChanged;
    public Action<Machine>? OpenMachineInTab { get; set; }
    public Func<string, bool>? IsMachineTabOpen { get; set; }
    public Func<string, bool>? IsMachineRunning { get; set; }
    public Func<bool>? HasOtherRunningMachines { get; set; }
    public Func<string, bool>? IsPersonaUsedInAnotherTab { get; set; }

    public void SetDisplayActive(bool active)
    {
        _displayActive = active;
        if (active) WakeDisplay();
    }

    private void WakeDisplay()
    {
        try { _displayWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task WaitForVisibleDisplayAsync()
    {
        while (!_displayActive && _recording is not { IsStopped: false })
            await _displayWake.WaitAsync(_lifetime.Token);
    }

    private bool _desktopFullscreen;
    private bool _chatWasFloating;
    private Grid? _workspaceRoot;
    private Control? _workspaceHeader;
    private Control? _workspaceSidebar;
    private Grid? _desktopGrid;

    public void SetDesktopFullscreen(bool fullscreen)
    {
        if (_desktopFullscreen == fullscreen) return;
        _desktopFullscreen = fullscreen;
        if (fullscreen) { _chatWasFloating = _settings.ChatFloating; _settings.ChatFloating = true; }
        else _settings.ChatFloating = _chatWasFloating;
        ApplyDesktopFullscreen();
    }

    private void ApplyDesktopFullscreen()
    {
        if (_workspaceRoot == null || _platform.PreferCompactLayout) return;
        _workspaceRoot.Margin = new Avalonia.Thickness(_desktopFullscreen ? 0 : 18);
        if (_workspaceHeader != null) _workspaceHeader.IsVisible = !_desktopFullscreen;
        if (_workspaceSidebar != null) _workspaceSidebar.IsVisible = !_desktopFullscreen;
        if (_workspaceRoot.ColumnDefinitions.Count > 1)
            _workspaceRoot.ColumnDefinitions[0].Width = new GridLength(_desktopFullscreen ? 0 : 190);
        _workspaceRoot.ColumnSpacing = _desktopFullscreen ? 0 : 10;
        if (_desktopGrid != null)
            foreach (var child in _desktopGrid.Children)
                if (!ReferenceEquals(child, _screen)) child.IsVisible = !_desktopFullscreen;
        ApplyChatLayout();
    }
}
