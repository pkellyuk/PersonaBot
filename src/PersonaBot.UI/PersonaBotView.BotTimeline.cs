using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The bot timeline: a slim strip down the left of the desktop listing the bots working in the background, each with
/// its avatar, name and a one-line status (its latest status line), and those that have finished, need the person, or
/// got stuck, with that news in a line. Click one to open its chat; stop a working one, or dismiss a result, from its
/// row. It shows only while there's something in it.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>A finished background run, kept in the timeline until the person opens it or dismisses it.</summary>
    private sealed record TimelineResult(Persona Persona, string ChatId, string Title, BotNewsKind? Kind, string Line, DateTime At);

    private readonly List<TimelineResult> _timelineResults = [];
    private readonly StackPanel _timelineRows = new() { Spacing = 4 };
    private Border? _botTimeline;
    // Ticks the "working · 3 min" times while anything works in the background.
    private Avalonia.Threading.DispatcherTimer? _timelineClock;

    /// <summary>The strip (built once; hidden while empty).</summary>
    private Control BuildBotTimeline()
    {
        if (_botTimeline != null) return _botTimeline;
        var header = new TextBlock
        {
            Text = Loc.Text("BOTS AT WORK"), FontSize = 10, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.8, Foreground = Brush("#7D8BA6"),
            Margin = new Thickness(6, 2, 6, 6)
        };
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(new ScrollViewer { Content = _timelineRows, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        _botTimeline = new Border
        {
            Child = stack, Width = 214, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(6, 8), IsVisible = false,
            Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        ToolTip.SetTip(_botTimeline, Loc.Text("Bots carrying on in the background, and what they've finished. Click one to open its chat."));
        _timelineClock = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timelineClock.Tick += (_, _) => { if (_background.Count > 0) RefreshBotTimeline(); };
        _timelineClock.Start();
        Trace.WriteLine("PersonaBotView.BuildBotTimeline: built");
        return _botTimeline;
    }

    /// <summary>Redraws the strip: working bots first (newest last), then results (newest first).</summary>
    private void RefreshBotTimeline()
    {
        if (_botTimeline == null) return;
        _timelineRows.Children.Clear();
        foreach (var run in _background)
            _timelineRows.Children.Add(TimelineRow(run.Persona, run.Chat.Control.IsPaused ? "Goal paused" : run.Activity, null, run.Started, run, null));
        foreach (var result in Enumerable.Reverse(_timelineResults)) _timelineRows.Children.Add(TimelineRow(result.Persona, result.Line, result.Kind, result.At, null, result));
        _botTimeline.IsVisible = _timelineRows.Children.Count > 0;
        Trace.WriteLine($"PersonaBotView.RefreshBotTimeline: {_background.Count} working, {_timelineResults.Count} result(s)");
    }

    /// <summary>One bot in the strip: avatar with a state dot, name and state, the one-line status, and stop/dismiss.</summary>
    private Control TimelineRow(Persona persona, string line, BotNewsKind? kind, DateTime at, ChatRun? working, TimelineResult? result)
    {
        var (dot, state) = working != null ? ("#34D399", $"working · {Since(at)}")
            : kind switch
            {
                BotNewsKind.NeedsYou => ("#FBBF24", "needs you"),
                BotNewsKind.Done => (SwitchAccent, "done"),
                BotNewsKind.Stuck => ("#F87171", "stuck"),
                _ => ("#8E9AB3", "stopped")
            };
        var avatar = new Panel { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top };
        avatar.Children.Add(AvatarImage(persona.Avatar, 30));
        avatar.Children.Add(new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = Brush(dot), BorderBrush = Brush(SwitchBar), BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom
        });
        var name = new TextBlock
        {
            Inlines = [new Avalonia.Controls.Documents.Run(persona.Name) { Foreground = Brush(persona.Colour), FontWeight = FontWeight.SemiBold },
                new Avalonia.Controls.Documents.Run("  " + state) { Foreground = Brush("#7D8BA6"), FontSize = 10.5 }],
            FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var status = new TextBlock
        {
            Text = ActivityText.Cap(line), FontSize = 11.5, Foreground = Brush("#C9D5E8"), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        };
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        text.Children.Add(status);
        // Stop a working bot; dismiss a result.
        var action = UiKit.IconButton(UiIcons.Close, working != null ? $"Stop {persona.Name}" : "Dismiss", small: true);
        action.VerticalAlignment = VerticalAlignment.Top;
        action.Click += (_, e) =>
        {
            e.Handled = true;
            if (working != null) StopBackground(working);
            else if (result != null) DismissTimelineResult(result.Persona.Id, result.ChatId);
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(avatar);
        Grid.SetColumn(text, 1); row.Children.Add(text);
        Grid.SetColumn(action, 2); row.Children.Add(action);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0),
            Background = kind == BotNewsKind.NeedsYou ? new SolidColorBrush(Color.FromArgb(36, 0xFB, 0xBF, 0x24)) : Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Resources["ButtonBackgroundPointerOver"] = Brush(SwitchHover);
        button.Resources["ButtonBackgroundPressed"] = Brush(SwitchHover);
        ToolTip.SetTip(button, Loc.Format("{0} · {1}\n{2}\nClick to open its chat.", persona.Name, state, line));
        var chatId = working?.ChatId ?? result!.ChatId;
        button.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.TimelineRow: open {persona.Id}'s chat {chatId}");
            _ = OpenBotChatAsync(persona, chatId);
        };
        return button;
    }

    private static string Since(DateTime at)
    {
        var minutes = (int)(DateTime.Now - at).TotalMinutes;
        return minutes < 1 ? "just now" : minutes < 60 ? $"{minutes} min" : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>A background run finished: its result goes in the timeline (replacing an older one for the same chat).</summary>
    private void AddTimelineResult(ChatRun run, BotNewsKind? kind, string line)
    {
        _timelineResults.RemoveAll(r => r.Persona.Id == run.Persona.Id && r.ChatId == run.ChatId);
        _timelineResults.Add(new TimelineResult(run.Persona, run.ChatId, run.Title, kind, line, DateTime.Now));
        // Kept short: the newest few.
        while (_timelineResults.Count > 8) _timelineResults.RemoveAt(0);
        RefreshBotTimeline();
    }

    /// <summary>The person has seen a result (opened its chat, or dismissed it).</summary>
    private void DismissTimelineResult(string personaId, string chatId)
    {
        if (_timelineResults.RemoveAll(r => r.Persona.Id == personaId && r.ChatId == chatId) == 0) return;
        Trace.WriteLine($"PersonaBotView.DismissTimelineResult: {personaId}'s chat {chatId}");
        RefreshBotTimeline();
    }
}
