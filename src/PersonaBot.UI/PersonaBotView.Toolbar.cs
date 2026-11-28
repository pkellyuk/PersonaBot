using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace PersonaBot;

/// <summary>
/// The desktop toolbar: equal-height groups in a horizontally scrollable row, with the layout controls pinned.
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
    private void WireBottomPanelToggle()
    {
        Trace.WriteLine($"PersonaBotView.BuildBottomPanelToggle: collapsed={_settings.BottomPanelCollapsed}");
        _bottomPanelToggle.Click += (_, _) =>
        {
            _settings.BottomPanelCollapsed = !_settings.BottomPanelCollapsed;
            Trace.WriteLine($"PersonaBotView: bottom panel {(_settings.BottomPanelCollapsed ? "collapsed" : "expanded")}");
            ApplyBottomPanel();
            SaveChatPreferences();
        };
    }

    /// <summary>
    /// Collapsed, the recordings strip goes and the toolbar is a slim icon row (the Control switch stays: who has the
    /// desktop always matters), giving the desktop the height. Expanded, both are back as the person left them.
    /// </summary>
    private void ApplyBottomPanel()
    {
        var collapsed = _settings.BottomPanelCollapsed && !_compactToolbar;
        Trace.WriteLine($"PersonaBotView.ApplyBottomPanel: {(collapsed ? "collapsed" : "expanded")} (setting={_settings.BottomPanelCollapsed}, compact={_compactToolbar})");
        if (_timelinePanel != null) _timelinePanel.IsVisible = !collapsed && !_desktopFullscreen;
        if (_bottomControls != null) _bottomControls.Margin = new Thickness(12, collapsed ? 6 : 12, 12, collapsed ? 6 : 12);
        UiKit.Look(_bottomPanelToggle, collapsed ? UiIcons.ChevronUp : UiIcons.ChevronDown, collapsed ? Loc.Text("Show the recordings and toolbar") : Loc.Text("Collapse the recordings and toolbar"),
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
        _compactToolbar = compact;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(BuildControlSwitch());
        line.Children.Add(ToolbarActions(_botScreenButton, _mainDisplayButton, _pause));
        line.Children.Add(ToolbarActions(_freeze, _draw, _undoDrawing, _clearDrawing, _attach));
        line.Children.Add(ToolbarActions(_snapshotButton, _recordButton, _tagsButton));
        if (BuildMicPicker() is { } microphone) line.Children.Add(microphone);
        line.Children.Add(BuildSoundPill());
        line.Children.Add(BuildBotSwitch());
        var toolbar = new DockPanel();
        if (!compact)
        {
            WireBottomPanelToggle();
            var layout = ToolbarActions(_bottomPanelToggle, _toolbarToggle);
            layout.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(layout, Dock.Left);
            toolbar.Children.Add(layout);
        }
        toolbar.Children.Add(new ScrollViewer
        {
            Content = line,
            AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        _toolbarToggle.IsVisible = !compact;
        UpdateToolbarLooks();
        Trace.WriteLine("PersonaBotView.BuildDesktopToolbar exit");
        return toolbar;
    }

    private static Border ToolbarPill(Control content) => new()
    {
        Child = content, Height = 56, Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18), Padding = new Thickness(3),
        VerticalAlignment = VerticalAlignment.Top
    };

    private static Border ToolbarActions(params Button[] buttons)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0);
            group.Children.Add(button);
        }
        var pill = ToolbarPill(group);
        UiKit.QuietButtons(pill);
        return pill;
    }

    /// <summary>Every toolbar button's icon and label for the current state: paused or not, frozen or not, recording or not.</summary>
    private void UpdateToolbarLooks()
    {
        var icons = ToolbarIconsOnly;
        UpdateBotScreenButton(icons);
        UpdateMainDisplayButton(icons);
        if (_pauseReady) UiKit.Look(_pause, UiIcons.Play, Loc.Text("Resume AI"), icons, "#34D399", filled: true, tip: Loc.Text("Let the AI carry on"));
        else UiKit.Look(_pause, UiIcons.Pause, Loc.Text("Pause AI"), icons, tip: Loc.Text("Pause the AI after its current action; the desktop stays live for you"));
        UiKit.Look(_freeze, UiIcons.Freeze, _frozen ? Loc.Text("Unfreeze") : Loc.Text("Freeze"), icons, _frozen ? "#7DD3FC" : null,
            tip: _frozen ? Loc.Text("Back to the live desktop") : Loc.Text("Freeze the screen (pausing the AI) to draw on it and attach it"));
        UiKit.Look(_draw, UiIcons.Draw, Loc.Text("Draw"), icons, tip: Loc.Text("Draw on the screen to show the bot something (circle it, point at it). It goes with your next message."));
        UiKit.Look(_undoDrawing, UiIcons.Undo, Loc.Text("Undo"), icons, tip: Loc.Text("Undo your last stroke"));
        UiKit.Look(_clearDrawing, UiIcons.Erase, Loc.Text("Clear"), icons, tip: Loc.Text("Clear your drawing"));
        UiKit.Look(_attach, UiIcons.Attach, Loc.Text("Attach"), icons, tip: Loc.Text("Attach the frozen, annotated screen to your message"));
        UiKit.Look(_snapshotButton, UiIcons.Camera, Loc.Text("Snapshot"), icons, tip: Loc.Text("Save a screenshot to the timeline (with the bots' marks and your drawing)"));
        if (_recording is { IsStopped: false } recording)
            UiKit.Look(_recordButton, UiIcons.Stop, Loc.Format("Stop {0}", Clock(recording.Elapsed)), icons, "#F87171", filled: true, tip: Loc.Text("Stop recording"));
        else UiKit.Look(_recordButton, UiIcons.Record, Loc.Text("Record"), icons, "#F87171", filled: true, tip: Loc.Text("Record the desktop to the timeline"));
        UiKit.Look(_tagsButton, UiIcons.Tags, Loc.Text("Tags"), icons, "#22D3EE",
            tip: _platform.ScreenTagger == null ? Loc.Text("No local vision model is installed with this copy of PersonaBot") : Loc.Text("Tag controls and everyday objects on the desktop live, with a local vision model on this PC's GPU"));
        UiKit.Look(_toolbarToggle, icons ? UiIcons.ChevronRight : UiIcons.ChevronLeft, icons ? Loc.Text("Show labels") : Loc.Text("Icons only"), iconOnly: true, UiKit.Muted);
    }
}
