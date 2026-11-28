using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot.Mascot;

/// <summary>
/// A background bot's news, in person: when a bot working in the background finishes, needs the person, or gets stuck
/// (PersonaBotView.BackgroundNews), its 3D bot flies in beside the bot on screen (the guide, or the helper bot; else
/// the right of the window), says a word, and a small card under it gives its news with "Open" and "Later". It speaks
/// the news in its own voice only when nothing else is being said (PersonaBotView.SayNewsAsync). Then it flies off.
/// One at a time: news arriving meanwhile waits its turn.
/// </summary>
public sealed class BotNewsFlyIn : Canvas
{
    /// <summary>How long a piece of news stays if the person does nothing.</summary>
    public static readonly TimeSpan Shown = TimeSpan.FromSeconds(40);

    private readonly MascotLayer _layer;
    private readonly Func<MascotActor?> _currentBot;
    private readonly Queue<(PersonaBotView View, PersonaBotView.BotNews News)> _waiting = new();
    private readonly Border _card;
    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _line = new() { FontSize = 12.5, Foreground = new SolidColorBrush(Color.Parse("#E8EEF8")), TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };
    private readonly Button _open = new() { Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(14), FontSize = 12, FontWeight = FontWeight.SemiBold };
    private readonly Button _later = new() { Content = Loc.Text("Later"), Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(14), FontSize = 12 };
    private MascotActor? _actor;
    private PersonaBotView.BotNews? _news;
    private long _shownAt;
    private bool _leaving;

    /// <param name="currentBot">The bot on screen to fly in beside (the guide's, or the helper bot), or null.</param>
    public BotNewsFlyIn(MascotLayer layer, Func<MascotActor?> currentBot)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(currentBot);
        _layer = layer;
        _currentBot = currentBot;
        _open.Background = new SolidColorBrush(Color.Parse("#76DCC6"));
        _open.Foreground = new SolidColorBrush(Color.Parse("#0E1A2A"));
        _later.Background = new SolidColorBrush(Color.Parse("#22324C"));
        _later.Foreground = new SolidColorBrush(Color.Parse("#C9D5E8"));
        _open.Cursor = _later.Cursor = new Cursor(StandardCursorType.Hand);
        _open.Click += (_, _) => Close(open: true);
        _later.Click += (_, _) => Close(open: false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(_open);
        buttons.Children.Add(_later);
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(_title);
        stack.Children.Add(_line);
        stack.Children.Add(buttons);
        _card = new Border
        {
            Child = stack, Padding = new Thickness(12, 10), CornerRadius = new CornerRadius(12), IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#101A2B")), BorderBrush = new SolidColorBrush(Color.Parse("#2A3B57")), BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 8 24 0 #8C000000")
        };
        Children.Add(_card);
        // Empty canvas lets clicks through to what's under it; only the card takes them.
        IsHitTestVisible = true;
        Background = null;
        _layer.Frame += OnFrame;
        PersonaBotView.BackgroundNews += OnNews;
        Trace.WriteLine("BotNewsFlyIn: listening for background bots' news");
    }

    private void OnNews(PersonaBotView view, PersonaBotView.BotNews news)
    {
        Trace.WriteLine($"BotNewsFlyIn.OnNews: {news.Persona.Id} {news.Kind}: {news.Line.Length} chars ({_waiting.Count} waiting, showing={_news != null})");
        _waiting.Enqueue((view, news));
        if (_news == null) ShowNext();
    }

    private void ShowNext()
    {
        if (_news != null || !_waiting.TryDequeue(out var next)) return;
        var (view, news) = next;
        _news = news;
        _leaving = false;
        _shownAt = Environment.TickCount64;
        var (word, colour, state) = news.Kind switch
        {
            PersonaBotView.BotNewsKind.NeedsYou => (Loc.Text("Can I have a minute?"), "#FBBF24", Loc.Text("needs you")),
            PersonaBotView.BotNewsKind.Stuck => (Loc.Text("I'm stuck!"), "#F87171", Loc.Text("is stuck")),
            _ => (Loc.Text("All done!"), "#76DCC6", Loc.Text("has finished"))
        };
        _title.Inlines = [new Avalonia.Controls.Documents.Run(news.Persona.Name) { Foreground = new SolidColorBrush(Color.Parse(news.Persona.Colour)) },
            new Avalonia.Controls.Documents.Run(" " + state) { Foreground = new SolidColorBrush(Color.Parse(colour)) }];
        _line.Text = news.Line;
        _open.Content = Loc.Format("Open {0}", news.Persona.Name);
        var width = (float)Math.Max(_layer.Bounds.Width, 400);
        var height = (float)Math.Max(_layer.Bounds.Height, 300);
        var target = Beside(width, height);
        Trace.WriteLine($"BotNewsFlyIn.ShowNext: {news.Persona.Id} flies in to {target.X:0},{target.Y:0}");
        if (!_layer.Broken)
        {
            _actor = _layer.Add(news.Persona.Name, MascotTour.ModelFor(news.Persona), new Vector2(width + 120, target.Y - 120));
            _ = _actor.FlyTo(target);
            _ = _actor.Say(word, 3);
        }
        _card.IsVisible = true;
        _ = view.SayNewsAsync(news, word, _actor);
    }

    /// <summary>Where it hovers: left of the bot on screen, else the right of the window, two-thirds up.</summary>
    private Vector2 Beside(float width, float height)
    {
        if (_currentBot() is { } bot)
        {
            var x = Math.Clamp(bot.Position.X - bot.Height * 1.6f, 120, width - 120);
            return new Vector2(x, Math.Clamp(bot.Position.Y, 140, height - 160));
        }
        return new Vector2(width - 260, height * 0.4f);
    }

    private void OnFrame(float dt)
    {
        if (_news == null) return;
        if (!_leaving && Environment.TickCount64 - _shownAt > Shown.TotalMilliseconds)
        {
            Trace.WriteLine("BotNewsFlyIn.OnFrame: the news timed out");
            Close(open: false);
            return;
        }
        // The card sits under the bot (or where the bot would be).
        _card.Measure(Size.Infinity);
        var size = _card.DesiredSize;
        var at = _actor?.Position ?? Beside((float)Bounds.Width, (float)Bounds.Height);
        var botHeight = _actor?.Height ?? 110;
        var left = Math.Clamp(at.X - size.Width / 2, 8, Math.Max(8, Bounds.Width - size.Width - 8));
        var top = Math.Clamp(at.Y + botHeight * 0.55, 8, Math.Max(8, Bounds.Height - size.Height - 8));
        SetLeft(_card, left);
        SetTop(_card, top);
    }

    /// <summary>The person answered (Open) or let it go (Later, or it timed out): the bot flies off, and the next news comes.</summary>
    private void Close(bool open)
    {
        if (_news is not { } news || _leaving) return;
        Trace.WriteLine($"BotNewsFlyIn.Close: {news.Persona.Id}, open={open}");
        _leaving = true;
        _card.IsVisible = false;
        if (open) news.Open();
        var actor = _actor;
        _actor = null;
        if (actor == null)
        {
            Finish();
            return;
        }
        _ = LeaveAsync(actor);
    }

    private async Task LeaveAsync(MascotActor actor)
    {
        try
        {
            await actor.FlyTo(new Vector2((float)_layer.Bounds.Width + 160, actor.Position.Y - 140));
        }
        finally
        {
            _layer.Remove(actor);
            Finish();
        }
    }

    private void Finish()
    {
        _news = null;
        _leaving = false;
        ShowNext();
    }
}
