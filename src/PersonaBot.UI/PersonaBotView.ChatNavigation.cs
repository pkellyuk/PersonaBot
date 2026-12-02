using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Chat navigation and visibility, after Automaton's chat (ChatView's round ↑/↓ buttons, and its "Show
/// Thinking" / "Show Tool Calls" checkboxes). In PersonaBot the arrows step between your own messages
/// (the blue boxes) on click and jump to the start or end when held. The checkboxes are global settings.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Button _previousMine = NavigationButton(UiIcons.ChevronUp, Loc.Text("Previous message you sent. Hold to jump to the start."));
    private readonly Button _nextMine = NavigationButton(UiIcons.ChevronDown, Loc.Text("Next message you sent or latest reply. Hold to jump to the end."));
    private readonly ToggleButton _showThinking = new();
    private readonly ToggleButton _showToolCalls = new();

    /// <summary>Automaton's round 40px scroll button.</summary>
    private static Button NavigationButton(string icon, string tip)
    {
        var button = UiKit.Kind(new Button(), ButtonKind.Secondary);
        button.Width = 36; button.Height = 36; button.CornerRadius = new CornerRadius(18); button.Padding = new Thickness(0); button.IsVisible = false;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Content = UiIcons.Icon(icon, Brushes.White, 16);
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>The transcript with the arrows floating over its right-hand side, as in Automaton.</summary>
    private Control BuildTranscriptWithNavigation(ScrollViewer scroll)
    {
        ArgumentNullException.ThrowIfNull(scroll);
        Trace.WriteLine("PersonaBotView.BuildTranscriptWithNavigation: wiring the transcript arrows");
        var layer = new Grid();
        layer.Children.Add(scroll);
        var arrows = new Canvas { ZIndex = 1 };
        Canvas.SetTop(_previousMine, 14); Canvas.SetRight(_previousMine, 22);
        Canvas.SetBottom(_nextMine, 14); Canvas.SetRight(_nextMine, 22);
        arrows.Children.Add(_previousMine); arrows.Children.Add(_nextMine);
        layer.Children.Add(arrows);
        WireNavigationArrow(_previousMine, scroll, previous: true);
        WireNavigationArrow(_nextMine, scroll, previous: false);
        scroll.ScrollChanged += (_, _) => UpdateNavigationArrows();
        scroll.SizeChanged += (_, _) => UpdateNavigationArrows();
        return layer;
    }

    private void WireNavigationArrow(Button button, ScrollViewer scroll, bool previous)
    {
        var held = false;
        var hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        hold.Tick += (_, _) =>
        {
            hold.Stop();
            if (!button.IsPressed || !button.IsEffectivelyVisible) return;
            held = true;
            if (previous) scroll.Offset = new Vector(scroll.Offset.X, 0);
            else scroll.ScrollToEnd();
        };
        button.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            held = false;
            hold.Start();
        }, handledEventsToo: true);
        button.AddHandler(InputElement.PointerReleasedEvent, (_, _) => hold.Stop(), handledEventsToo: true);
        button.PointerCaptureLost += (_, _) => hold.Stop();
        button.PointerExited += (_, _) => hold.Stop();
        button.DetachedFromVisualTree += (_, _) => hold.Stop();
        button.KeyDown += (_, _) => held = false;
        button.Click += (_, _) =>
        {
            if (!held) StepThroughMine(previous);
            held = false;
        };
    }

    /// <summary>Where each of your messages starts, in the transcript's scroll coordinates.</summary>
    private IReadOnlyList<double> MineOffsets() => _messages.Children
        .Where(c => c.IsVisible && Equals(c.Tag, "You"))
        .Select(c => c.Bounds.Y + _messages.Margin.Top)
        .ToList();

    /// <summary>Scrolls so the previous (or next) of your messages is at the top; past the last, to the newest reply.</summary>
    private void StepThroughMine(bool previous)
    {
        if (_scroll == null)
        {
            Trace.WriteLine("PersonaBotView.StepThroughMine: no transcript scroll yet, nothing to do");
            return;
        }
        var offset = _scroll.Offset.Y;
        var target = TranscriptNavigation.Target(MineOffsets(), offset, previous);
        Trace.WriteLine($"PersonaBotView.StepThroughMine: {(previous ? "previous" : "next")} from {offset:0} to {(target?.ToString("0") ?? "the end")}");
        if (target is { } y) _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, y - 8));
        else if (previous) _scroll.Offset = new Vector(_scroll.Offset.X, 0);
        else _scroll.ScrollToEnd();
    }

    private void UpdateNavigationArrows()
    {
        if (_scroll == null) return;
        var bottom = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        _previousMine.IsVisible = _scroll.Offset.Y > 1;
        _nextMine.IsVisible = _scroll.Offset.Y < bottom - 1;
    }

    /// <summary>The Thinking and Tool calls toggles (lit while shown), kept in Settings for every chat and persona.</summary>
    private Control BuildChatVisibilityToggles()
    {
        Trace.WriteLine($"PersonaBotView.BuildChatVisibilityToggles: thinking={_settings.ShowThinking}, tools={_settings.ShowToolCalls}");
        _showThinking.IsChecked = _settings.ShowThinking;
        _showToolCalls.IsChecked = _settings.ShowToolCalls;
        AddChatHeaderLook(_showThinking, UiIcons.Thinking, Loc.Text("Thinking"), Loc.Text("Show the model's thinking in the chat"));
        AddChatHeaderLook(_showToolCalls, UiIcons.ToolCalls, Loc.Text("Tool calls"), Loc.Text("Show tool calls and their results in the chat"));
        _showThinking.IsCheckedChanged += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.BuildChatVisibilityToggles: Thinking toggled to {_showThinking.IsChecked == true}");
            _settings.ShowThinking = _showThinking.IsChecked == true; ApplyChatVisibility(); SaveChatPreferences();
        };
        _showToolCalls.IsCheckedChanged += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.BuildChatVisibilityToggles: Tool calls toggled to {_showToolCalls.IsChecked == true}");
            _settings.ShowToolCalls = _showToolCalls.IsChecked == true; ApplyChatVisibility(); SaveChatPreferences();
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(_showThinking); row.Children.Add(_showToolCalls);
        return row;
    }

    /// <summary>Whether a message of this role is shown under the current settings.</summary>
    private bool IsShown(string role) => role switch
    {
        "Thinking" => _settings.ShowThinking,
        "Tool" or "Result" => _settings.ShowToolCalls,
        _ => true
    };

    private void ApplyChatVisibility()
    {
        Trace.WriteLine($"PersonaBotView.ApplyChatVisibility enter: thinking={_settings.ShowThinking}, tools={_settings.ShowToolCalls}");
        foreach (var message in _messages.Children)
        {
            if (message.Tag is string role) message.IsVisible = IsShown(role);
        }
        Trace.WriteLine($"PersonaBotView.ApplyChatVisibility exit: {_messages.Children.Count(c => c.IsVisible)} of {_messages.Children.Count} messages shown");
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateNavigationArrows, Avalonia.Threading.DispatcherPriority.Loaded);
    }
}
