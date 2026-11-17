using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace PersonaBot;

/// <summary>
/// The desktop toolbar: one rounded bar of quiet icon buttons in four groups (the AI; annotating the screen;
/// capturing it; tagging it with the local vision model), each button's icon and label following its state. A chevron at the end collapses it to
/// icons only (remembered), with each label as its tooltip.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Button _undoDrawing = new() { IsEnabled = true };
    private readonly Button _clearDrawing = new() { IsEnabled = true };
    private readonly Button _toolbarToggle = new();

    private bool _compactToolbar;

    /// <summary>Icons only: chosen with the chevron, always on a phone-sized layout, and while the bottom panel is collapsed.</summary>
    private bool ToolbarIconsOnly => _compactToolbar || _settings.ToolbarCollapsed || _settings.BottomPanelCollapsed;

    private Control? _timelinePanel;
    private StackPanel? _bottomControls;
    private readonly Button _bottomPanelToggle = new() { VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The chevron that folds the bottom panel (recordings strip and toolbar) down, like the chat list folds left.</summary>
    private Control BuildBottomPanelToggle()
    {
        Trace.WriteLine($"PersonaBotView.BuildBottomPanelToggle: collapsed={_settings.BottomPanelCollapsed}");
        _bottomPanelToggle.Click += (_, _) =>
        {
            _settings.BottomPanelCollapsed = !_settings.BottomPanelCollapsed;
            Trace.WriteLine($"PersonaBotView: bottom panel {(_settings.BottomPanelCollapsed ? "collapsed" : "expanded")}");
            ApplyBottomPanel();
            SaveChatPreferences();
        };
        var frame = UiKit.Bar(_bottomPanelToggle);
        frame.VerticalAlignment = VerticalAlignment.Center;
        frame.Margin = new Thickness(10, 0, 0, 0);
        UiKit.QuietButtons(frame);
        return frame;
    }

    /// <summary>
    /// Collapsed, the recordings strip goes and the toolbar is a slim icon row (the Control switch stays: who has the
    /// desktop always matters), giving the desktop the height. Expanded, both are back as the person left them.
    /// </summary>
    private void ApplyBottomPanel()
    {
        var collapsed = _settings.BottomPanelCollapsed && !_compactToolbar;
        Trace.WriteLine($"PersonaBotView.ApplyBottomPanel: {(collapsed ? "collapsed" : "expanded")} (setting={_settings.BottomPanelCollapsed}, compact={_compactToolbar})");
        if (_timelinePanel != null) _timelinePanel.IsVisible = !collapsed;
        if (_bottomControls != null) _bottomControls.Margin = new Thickness(12, collapsed ? 6 : 12, 12, collapsed ? 6 : 12);
        UiKit.Look(_bottomPanelToggle, collapsed ? UiIcons.ChevronUp : UiIcons.ChevronDown, collapsed ? "Show the recordings and toolbar" : "Collapse the recordings and toolbar",
            iconOnly: true, UiKit.Muted);
        _toolbarToggle.IsVisible = !collapsed && !_compactToolbar;
        UpdateToolbarLooks();
    }

    private Control BuildDesktopToolbar(bool compact)
    {
        Trace.WriteLine($"PersonaBotView.BuildDesktopToolbar enter: compact={compact}, collapsed={_settings.ToolbarCollapsed}");
        _undoDrawing.Click += (_, _) => _screen.UndoAnnotation();
        _clearDrawing.Click += (_, _) => _screen.ClearAnnotations();
        _botScreenButton.Click += async (_, _) => await ToggleBotScreenAsync();
        _mainDisplayButton.Click += async (_, _) => await ToggleBotOnMainDisplayAsync();
        _toolbarToggle.Click += (_, _) =>
        {
            _settings.ToolbarCollapsed = !_settings.ToolbarCollapsed;
            Trace.WriteLine($"PersonaBotView: toolbar {(_settings.ToolbarCollapsed ? "collapsed to icons" : "expanded")}");
            UpdateToolbarLooks();
            SaveChatPreferences();
        };
        Control[][] groups =
        [
            [_botScreenButton, _mainDisplayButton],
            [_pause],
            [_freeze, _draw, _undoDrawing, _clearDrawing, _attach],
            [_snapshotButton, _recordButton],
            [_tagsButton]
        ];
        var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < groups.Length; i++)
        {
            if (i > 0) row.Children.Add(UiKit.Separator());
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var button in groups[i]) { button.Margin = new Thickness(0); group.Children.Add(button); }
            row.Children.Add(group);
        }
        var bar = new DockPanel();
        DockPanel.SetDock(_toolbarToggle, Dock.Right); bar.Children.Add(_toolbarToggle);
        bar.Children.Add(row);
        var frame = UiKit.Bar(bar);
        UiKit.QuietButtons(frame);
        // Control Off | On first, on its own like VRX's Controllers switch: who has the desktop matters most.
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left };
        line.Children.Add(BuildControlSwitch());
        // The microphone, right of Control: always in view, one click to change.
        if (BuildMicPicker() is { } microphone) line.Children.Add(microphone);
        // Sound beside it: mute and volume for everything PersonaBot plays.
        line.Children.Add(BuildSoundPill());
        // Bot control beside it, in the same style: how the helper bot behaves.
        line.Children.Add(BuildBotSwitch());
        line.Children.Add(frame);
        _compactToolbar = compact;
        _toolbarToggle.IsVisible = !compact;
        UpdateToolbarLooks();
        Trace.WriteLine("PersonaBotView.BuildDesktopToolbar exit");
        return line;
    }

    /// <summary>Every toolbar button's icon and label for the current state: paused or not, frozen or not, recording or not.</summary>
    private void UpdateToolbarLooks()
    {
        var icons = ToolbarIconsOnly;
        UpdateBotScreenButton(icons);
        UpdateMainDisplayButton(icons);
        if (_pauseReady) UiKit.Look(_pause, UiIcons.Play, Loc.Text("Resume AI"), icons, "#34D399", filled: true, tip: Loc.Text("Let the AI carry on"));
        else UiKit.Look(_pause, UiIcons.Pause, Loc.Text("Pause AI"), icons, tip: Loc.Text("Pause the AI after its current action; the desktop stays live for you"));
        UiKit.Look(_freeze, UiIcons.Freeze, _frozen ? "Unfreeze" : "Freeze", icons, _frozen ? "#7DD3FC" : null,
            tip: _frozen ? "Back to the live desktop" : "Freeze the screen (pausing the AI) to draw on it and attach it");
        UiKit.Look(_draw, UiIcons.Draw, Loc.Text("Draw"), icons, tip: Loc.Text("Draw on the screen to show the bot something (circle it, point at it). It goes with your next message."));
        UiKit.Look(_undoDrawing, UiIcons.Undo, Loc.Text("Undo"), icons, tip: Loc.Text("Undo your last stroke"));
        UiKit.Look(_clearDrawing, UiIcons.Erase, Loc.Text("Clear"), icons, tip: Loc.Text("Clear your drawing"));
        UiKit.Look(_attach, UiIcons.Attach, Loc.Text("Attach"), icons, tip: Loc.Text("Attach the frozen, annotated screen to your message"));
        UiKit.Look(_snapshotButton, UiIcons.Camera, Loc.Text("Snapshot"), icons, tip: Loc.Text("Save a screenshot to the timeline (with the bots' marks and your drawing)"));
        if (_recording is { IsStopped: false } recording)
            UiKit.Look(_recordButton, UiIcons.Stop, "Stop " + Clock(recording.Elapsed), icons, "#F87171", filled: true, tip: Loc.Text("Stop recording"));
        else UiKit.Look(_recordButton, UiIcons.Record, Loc.Text("Record"), icons, "#F87171", filled: true, tip: Loc.Text("Record the desktop to the timeline"));
        UiKit.Look(_tagsButton, UiIcons.Tags, Loc.Text("Tags"), icons, "#22D3EE",
            tip: _platform.ScreenTagger == null ? "No local vision model is installed with this copy of PersonaBot" : "Tag controls and everyday objects on the desktop live, with a local vision model on this PC's GPU");
        UiKit.Look(_toolbarToggle, icons ? UiIcons.ChevronRight : UiIcons.ChevronLeft, icons ? "Show labels" : "Icons only", iconOnly: true, UiKit.Muted);
    }
}
