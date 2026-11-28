using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The bot timeline: a slim strip down the left of the desktop listing live chat runs, each with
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
    internal Func<IEnumerable<PersonaBotView>>? BotActivityViews { get; set; }
    internal Action? ActivateMachineTab { get; set; }
    internal event Action? BotActivityChanged;

    private void PublishBotActivity()
    {
        if (BotActivityChanged is { } changed) changed();
        else RefreshBotTimeline();
    }

    /// <summary>The strip (built once; hidden while empty).</summary>
    private Control BuildBotTimeline()
    {
        if (_botTimeline != null) return _botTimeline;
        var header = new TextBlock
        {
            Text = Loc.Text("BOTS AT WORK"), FontSize = 10, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.8, Foreground = Brush("#7D8BA6"),
            Margin = new Thickness(6, 2, 6, 6)
        };
        var stack = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        stack.Children.Add(header);
        stack.Children.Add(new ScrollViewer { Content = _timelineRows, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        _botTimeline = new Border
        {
            Child = stack, Width = 214, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(6, 8), IsVisible = false,
            Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        ToolTip.SetTip(_botTimeline, Loc.Text("Active chats and recent results. Click a row to open its chat."));
        var clock = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        clock.Tick += (_, _) => { if (_botTimeline.IsVisible) RefreshBotTimeline(); };
        _botTimeline.AttachedToVisualTree += (_, _) => { RefreshBotTimeline(); clock.Start(); };
        _botTimeline.DetachedFromVisualTree += (_, _) => clock.Stop();
        Trace.WriteLine("PersonaBotView.BuildBotTimeline: built");
        return _botTimeline;
    }

    /// <summary>Redraws the strip: working bots first (newest last), then results (newest first).</summary>
    internal void RefreshBotTimeline()
    {
        if (_botTimeline == null) return;
        var running = (BotActivityViews?.Invoke() ?? [this])
            .SelectMany(view => view.LiveChatRuns().Select(run => (Owner: view, Run: run)))
            .OrderBy(item => item.Run.Started)
            .ToArray();
        _timelineRows.Children.Clear();
        foreach (var (owner, run) in running)
            _timelineRows.Children.Add(owner.TimelineRow(run.Persona, run.Title, run.Activity, null, run.Started, run, run.ChatId));
        foreach (var result in Enumerable.Reverse(_timelineResults))
        {
            if (running.Any(item => ReferenceEquals(item.Owner, this) && item.Run.Persona.Id == result.Persona.Id && item.Run.ChatId == result.ChatId)) continue;
            _timelineRows.Children.Add(TimelineRow(result.Persona, result.Title, result.Line, result.Kind, result.At, null, result.ChatId));
        }
        _botTimeline.IsVisible = _timelineRows.Children.Count > 0;
        Trace.WriteLine($"PersonaBotView.RefreshBotTimeline: {running.Length} active, {_timelineResults.Count} result(s)");
    }

    /// <summary>One bot in the strip: avatar with a state dot, name and state, the one-line status, and stop/dismiss.</summary>
    private Control TimelineRow(Persona persona, string title, string line, BotNewsKind? kind, DateTime at, ChatRun? working, string chatId)
    {
        var (dot, state) = kind switch
        {
            BotNewsKind.NeedsYou => ("#FBBF24", Loc.Text("needs you")),
            BotNewsKind.Done => (SwitchAccent, Loc.TextFor("bot timeline state", "done")),
            BotNewsKind.Stuck => ("#F87171", Loc.Text("stuck")),
            _ => ("#8E9AB3", Loc.TextFor("bot timeline state", "stopped"))
        };
        if (working != null)
        {
            var (label, colour) = RunStatus(working);
            (dot, state) = (colour, label == "Working" ? Loc.Format("working · {0}", Since(at)) : Loc.Text(label));
        }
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
        text.Children.Add(new TextBlock
        {
            Text = title, FontSize = 11.5, Foreground = Brush("#C9D5E8"), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        });
        text.Children.Add(status);
        // Stop a working bot; dismiss a result.
        var actionLabel = working != null ? Loc.Format("Stop {0}", title) : Loc.Text("Dismiss");
        var action = UiKit.IconButton(UiIcons.Close, actionLabel, small: true);
        AutomationProperties.SetName(action, actionLabel);
        action.IsEnabled = working?.Cancel.IsCancellationRequested != true;
        action.VerticalAlignment = VerticalAlignment.Top;
        action.Click += (_, e) =>
        {
            e.Handled = true;
            if (working == null) DismissTimelineResult(persona.Id, chatId);
            else if (!working.Finished.Task.IsCompleted)
            {
                if (ReferenceEquals(_current, working)) StopCurrentRun();
                else StopBackground(working);
            }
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
        AutomationProperties.SetName(button, $"{persona.Name} · {title} · {state}");
        ToolTip.SetTip(button, Loc.Format("{0} · {1}\n{2}\n{3}\nClick to open its chat.", persona.Name, state, title, line));
        button.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.TimelineRow: open {persona.Id}'s chat {chatId}");
            ActivateMachineTab?.Invoke();
            _ = OpenBotChatAsync(persona, chatId);
        };
        return button;
    }

    private static string Since(DateTime at)
    {
        var minutes = (int)(DateTime.Now - at).TotalMinutes;
        return minutes < 1 ? Loc.Text("just now") : minutes < 60 ? $"{minutes} min" : Loc.Format("{0} h {1} min", minutes / 60, minutes % 60);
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
