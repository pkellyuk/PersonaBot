using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// Chat navigation and visibility, after Automaton's chat (ChatView's round ↑/↓ buttons, and its "Show
/// Thinking" / "Show Tool Calls" checkboxes). In PersonaBot the arrows step between your own messages
/// (the blue boxes) rather than jumping to the very top or bottom; the checkboxes are global settings.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Button _previousMine = NavigationButton("↑", "Previous message you sent");
    private readonly Button _nextMine = NavigationButton("↓", "Next message you sent, or the latest reply");
    private readonly CheckBox _showThinking = new() { Content = "Thinking", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _showToolCalls = new() { Content = "Tool calls", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Automaton's round 40px scroll button.</summary>
    private static Button NavigationButton(string glyph, string tip)
    {
        var button = new Button
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Padding = new Thickness(0), IsVisible = false,
            Background = Brush("#1B263B"), BorderBrush = Brush("#76839D"), BorderThickness = new Thickness(1),
            Content = new TextBlock { Text = glyph, FontSize = 20, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>The transcript with the arrows floating over its right-hand side, as in Automaton.</summary>
    private Control BuildTranscriptWithNavigation(ScrollViewer scroll)
    {
        ArgumentNullException.ThrowIfNull(scroll);
        var layer = new Grid();
        layer.Children.Add(scroll);
        var arrows = new Canvas { ZIndex = 1 };
        Canvas.SetTop(_previousMine, 14); Canvas.SetRight(_previousMine, 22);
        Canvas.SetBottom(_nextMine, 14); Canvas.SetRight(_nextMine, 22);
        arrows.Children.Add(_previousMine); arrows.Children.Add(_nextMine);
        layer.Children.Add(arrows);
        _previousMine.Click += (_, _) => StepThroughMine(previous: true);
        _nextMine.Click += (_, _) => StepThroughMine(previous: false);
        scroll.ScrollChanged += (_, _) => UpdateNavigationArrows();
        scroll.SizeChanged += (_, _) => UpdateNavigationArrows();
        return layer;
    }

    /// <summary>Where each of your messages starts, in the transcript's scroll coordinates.</summary>
    private IReadOnlyList<double> MineOffsets() => _messages.Children
        .Where(c => c.IsVisible && Equals(c.Tag, "You"))
        .Select(c => c.Bounds.Y + _messages.Margin.Top)
        .ToList();

    /// <summary>Scrolls so the previous (or next) of your messages is at the top; past the last, to the newest reply.</summary>
    private void StepThroughMine(bool previous)
    {
        if (_scroll == null) return;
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

    /// <summary>The Thinking and Tool calls checkboxes, kept in Settings for every chat and persona.</summary>
    private Control BuildChatVisibilityToggles()
    {
        _showThinking.IsChecked = _settings.ShowThinking;
        _showToolCalls.IsChecked = _settings.ShowToolCalls;
        ToolTip.SetTip(_showThinking, "Show the model's thinking in the chat");
        ToolTip.SetTip(_showToolCalls, "Show tool calls and their results in the chat");
        _showThinking.IsCheckedChanged += (_, _) => { _settings.ShowThinking = _showThinking.IsChecked == true; ApplyChatVisibility(); SaveChatPreferences(); };
        _showToolCalls.IsCheckedChanged += (_, _) => { _settings.ShowToolCalls = _showToolCalls.IsChecked == true; ApplyChatVisibility(); SaveChatPreferences(); };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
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
        Trace.WriteLine($"PersonaBotView.ApplyChatVisibility: thinking={_settings.ShowThinking}, tools={_settings.ShowToolCalls}");
        foreach (var message in _messages.Children)
        {
            if (message.Tag is string role) message.IsVisible = IsShown(role);
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateNavigationArrows, Avalonia.Threading.DispatcherPriority.Loaded);
    }
}

/// <summary>Which of your messages the chat's ↑/↓ arrows go to.</summary>
public static class TranscriptNavigation
{
    /// <summary>
    /// The scroll offset of the message to go to: the nearest of <paramref name="mine"/> above the top of
    /// the view (previous) or below it (next), or null when there is none in that direction.
    /// </summary>
    public static double? Target(IReadOnlyList<double> mine, double offset, bool previous)
    {
        ArgumentNullException.ThrowIfNull(mine);
        // A message already at the top (within the 8px margin the jump leaves, and a little slack) counts as current.
        const double slack = 12;
        return previous
            ? mine.Where(y => y < offset - slack + 8).Select(y => (double?)y).LastOrDefault()
            : mine.Where(y => y > offset + slack).Select(y => (double?)y).FirstOrDefault();
    }
}
