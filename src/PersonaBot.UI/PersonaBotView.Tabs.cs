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
    /// <summary>The machine's state. It stays English: code compares it and the Android companion receives it. Show it with Loc.Text(state).</summary>
    public string MachineState => _closing ? Loc.Mark("Closing") : _booting ? Loc.Mark("Starting") : _healthCancellation != null ? Loc.Mark("Checking health") : _vm != null ? Loc.Mark("Running") : Loc.Mark("Stopped");
    public event Action? MachineStateChanged;

    /// <summary>Where the machine tabs sit in this view: under the header, above the chat list and desktop.</summary>
    public ContentControl TabBarSlot { get; } = new();

    /// <summary>Raised once the workspace (and so <see cref="TabBarSlot"/>) is on screen, after setup if there was one.</summary>
    public event Action? WorkspaceShown;

    /// <summary>Whether the workspace, with its tab slot, has been built (not during setup).</summary>
    public bool HasWorkspace => _workspace != null;
    public Action<Machine>? OpenMachineInTab { get; set; }
    public Func<string, bool>? IsMachineTabOpen { get; set; }
    public Func<string, bool>? IsMachineRunning { get; set; }
    public Func<bool>? HasOtherRunningMachines { get; set; }
    public Func<string, bool>? IsPersonaUsedInAnotherTab { get; set; }

    public void SetDisplayActive(bool active)
    {
        if (_displayActive != active) System.Diagnostics.Trace.WriteLine($"PersonaBotView.SetDisplayActive: {_persona.Id} on {_machine?.Id ?? "(no machine)"} display {(active ? "active" : "inactive")}");
        if (_displayActive != active) _clipboardEpoch++;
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
        var waiting = !_displayActive && _recording is not { IsStopped: false };
        if (waiting) System.Diagnostics.Trace.WriteLine($"PersonaBotView.WaitForVisibleDisplayAsync: {_persona.Id}'s display is hidden; pausing display updates");
        while (!_displayActive && _recording is not { IsStopped: false })
            await _displayWake.WaitAsync(_lifetime.Token);
        if (waiting) System.Diagnostics.Trace.WriteLine($"PersonaBotView.WaitForVisibleDisplayAsync: {_persona.Id}'s display is visible again (or recording); resuming");
    }

    private bool _desktopFullscreen;
    private Grid? _workspaceRoot;
    private Control? _workspaceHeader;
    private Control? _workspaceSidebar;
    private Grid? _desktopGrid;

    /// <summary>The desktop picture and timelines. Only the recordings strip is hidden in fullscreen.</summary>
    private Grid? _desktopStage;

    public void SetDesktopFullscreen(bool fullscreen)
    {
        if (_desktopFullscreen == fullscreen) return;
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.SetDesktopFullscreen: {_persona.Id} desktop fullscreen {(fullscreen ? "on" : "off")}");
        _desktopFullscreen = fullscreen;
        ApplyDesktopFullscreen();
    }

    private void ApplyDesktopFullscreen()
    {
        if (_workspaceRoot == null || _platform.PreferCompactLayout)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ApplyDesktopFullscreen: skipped (workspace built={_workspaceRoot != null}, compact={_platform.PreferCompactLayout})");
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ApplyDesktopFullscreen enter: fullscreen={_desktopFullscreen}");
        _workspaceRoot.Margin = new Avalonia.Thickness(_desktopFullscreen ? 0 : 18);
        if (_workspaceHeader != null) _workspaceHeader.IsVisible = !_desktopFullscreen;
        ApplyChatListHost();
        if (_desktopGrid != null)
            foreach (var child in _desktopGrid.Children)
                if (!ReferenceEquals(child, _desktopStage)) child.IsVisible = !_desktopFullscreen;
        if (_timelinePanel != null) ApplyBottomPanel();
        // The splash belongs to start-up only, not to leaving fullscreen.
        UpdateSplash();
        ApplyChatLayout();
        System.Diagnostics.Trace.WriteLine("PersonaBotView.ApplyDesktopFullscreen exit: layout applied");
    }
}
