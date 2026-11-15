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

    /// <summary>Icons only: chosen with the chevron, and always on a phone-sized layout.</summary>
    private bool ToolbarIconsOnly => _compactToolbar || _settings.ToolbarCollapsed;

    private Control BuildDesktopToolbar(bool compact)
    {
        Trace.WriteLine($"PersonaBotView.BuildDesktopToolbar enter: compact={compact}, collapsed={_settings.ToolbarCollapsed}");
        _undoDrawing.Click += (_, _) => _screen.UndoAnnotation();
        _clearDrawing.Click += (_, _) => _screen.ClearAnnotations();
        _toolbarToggle.Click += (_, _) =>
        {
            _settings.ToolbarCollapsed = !_settings.ToolbarCollapsed;
            Trace.WriteLine($"PersonaBotView: toolbar {(_settings.ToolbarCollapsed ? "collapsed to icons" : "expanded")}");
            UpdateToolbarLooks();
            SaveChatPreferences();
        };
        Control[][] groups =
        [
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
        if (_pauseReady) UiKit.Look(_pause, UiIcons.Play, "Resume AI", icons, "#34D399", filled: true, tip: "Let the AI carry on");
        else UiKit.Look(_pause, UiIcons.Pause, "Pause AI", icons, tip: "Pause the AI after its current action; the desktop stays live for you");
        UiKit.Look(_freeze, UiIcons.Freeze, _frozen ? "Unfreeze" : "Freeze", icons, _frozen ? "#7DD3FC" : null,
            tip: _frozen ? "Back to the live desktop" : "Freeze the screen (pausing the AI) to draw on it and attach it");
        UiKit.Look(_draw, UiIcons.Draw, "Draw", icons, tip: "Draw on the frozen screen");
        UiKit.Look(_undoDrawing, UiIcons.Undo, "Undo", icons, tip: "Undo your last stroke");
        UiKit.Look(_clearDrawing, UiIcons.Erase, "Clear", icons, tip: "Clear your drawing");
        UiKit.Look(_attach, UiIcons.Attach, "Attach", icons, tip: "Attach the frozen, annotated screen to your message");
        UiKit.Look(_snapshotButton, UiIcons.Camera, "Snapshot", icons, tip: "Save a screenshot to the timeline (with the bots' marks and your drawing)");
        if (_recording is { IsStopped: false } recording)
            UiKit.Look(_recordButton, UiIcons.Stop, "Stop " + Clock(recording.Elapsed), icons, "#F87171", filled: true, tip: "Stop recording");
        else UiKit.Look(_recordButton, UiIcons.Record, "Record", icons, "#F87171", filled: true, tip: "Record the desktop to the timeline");
        UiKit.Look(_tagsButton, UiIcons.Tags, "Tags", icons, "#22D3EE",
            tip: _platform.ScreenTagger == null ? "No local vision model is installed with this copy of PersonaBot" : "Tag controls and everyday objects on the desktop live, with a local vision model on this PC's GPU");
        UiKit.Look(_toolbarToggle, icons ? UiIcons.ChevronRight : UiIcons.ChevronLeft, icons ? "Show labels" : "Icons only", iconOnly: true, UiKit.Muted);
    }
}
