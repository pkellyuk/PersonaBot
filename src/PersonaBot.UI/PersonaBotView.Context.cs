using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The context (compression) indicator, after Automaton's chat status bar (ChatView.axaml and
/// ContextUsageRingGeometryConverter): a small ring that fills as the conversation uses the model's
/// context, with Automaton's "Context: n tokens / Max: m p%" text as its tooltip. Clicking it shows the
/// figures and "Compact now". Compaction itself runs automatically in TestingChat when the context
/// passes Automaton's trigger.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Avalonia.Controls.Shapes.Path _contextArc = new() { Stroke = Brush("#A78BFA"), StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _contextDetail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private Button? _contextRing;
    private Button? _compactNow;

    /// <summary>The ring button for the composer row.</summary>
    private Control BuildContextRing()
    {
        Trace.WriteLine("PersonaBotView.BuildContextRing enter");
        var ring = new Grid { Width = 18, Height = 18 };
        ring.Children.Add(new Ellipse { Width = 11, Height = 11, Stroke = Brush("#76839D"), StrokeThickness = 1.5, Opacity = 0.38, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        ring.Children.Add(_contextArc);
        _compactNow = UiKit.TextButton(Loc.Text("Compact now"), small: true); _compactNow.Margin = new Thickness(0, 8, 0, 0);
        ToolTip.SetTip(_compactNow, Loc.Text("Summarise the older messages now to free context"));
        _compactNow.Click += async (_, _) =>
        {
            Trace.WriteLine("PersonaBotView.BuildContextRing: Compact now clicked");
            await CompactNowAsync();
        };
        var flyoutContent = new StackPanel { Width = 240, Spacing = 4 };
        flyoutContent.Children.Add(new TextBlock { Text = Loc.Text("Context"), FontWeight = FontWeight.SemiBold });
        flyoutContent.Children.Add(_contextDetail);
        flyoutContent.Children.Add(new TextBlock
        {
            Text = Loc.Text("When the conversation nears the model's limit, older messages are summarised automatically. Set the limit in Settings (Max context tokens)."),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("#A9B5CC")
        });
        flyoutContent.Children.Add(_compactNow);
        _contextRing = UiKit.Kind(new Button
        {
            Content = ring, Padding = new Thickness(7), MinHeight = 32, VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout { Content = flyoutContent, Placement = PlacementMode.Top }
        }, ButtonKind.Quiet);
        UpdateContextRing(Loc.Text("Context: 0 tokens"));
        Trace.WriteLine("PersonaBotView.BuildContextRing exit");
        return _contextRing;
    }

    /// <summary>Follows a chat's usage: called once per chat, then on every change it reports.</summary>
    private void TrackContextUsage(TestingChat chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        Trace.WriteLine($"PersonaBotView.TrackContextUsage: chat {chat.ChatId}, {chat.ContextUsage}");
        chat.ContextUsageChanged += usage => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(chat, _chat)) UpdateContextRing(usage); });
        UpdateContextRing(chat.ContextUsage);
    }

    private void UpdateContextRing(string usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var percent = UsagePercent(usage);
        _contextArc.Data = RingGeometry(percent);
        _contextArc.Stroke = Brush(percent >= 90 ? "#F87171" : percent >= 75 ? "#FBBF24" : "#A78BFA");
        _contextDetail.Text = usage;
        if (_contextRing != null) ToolTip.SetTip(_contextRing, usage);
        if (_compactNow != null) _compactNow.IsEnabled = _run == null && _chat != null;
    }

    /// <summary>The percentage at the end of Automaton's usage text ("…  42%"), or 0 when it has none.</summary>
    internal static int UsagePercent(string usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var end = usage.LastIndexOf('%');
        if (end <= 0) return 0;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(usage[start - 1])) start--;
        return int.TryParse(usage[start..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 0, 100) : 0;
    }

    /// <summary>Automaton's ring arc (ContextUsageRingGeometryConverter): a 5.5-radius arc from twelve o'clock.</summary>
    internal static Geometry? RingGeometry(int percent) => RingPath(percent) is { } path ? Geometry.Parse(path) : null;

    /// <summary>The arc's path data, or null when there is nothing to draw.</summary>
    internal static string? RingPath(int percent)
    {
        if (percent <= 0) return null;
        if (percent >= 100) return "M8,2.5 A5.5,5.5 0 1 1 8,13.5 A5.5,5.5 0 1 1 8,2.5";
        var angle = (-90 + (360 * percent / 100.0)) * Math.PI / 180.0;
        var x = 8 + 5.5 * Math.Cos(angle);
        var y = 8 + 5.5 * Math.Sin(angle);
        return FormattableString.Invariant($"M8,2.5 A5.5,5.5 0 {(percent > 50 ? 1 : 0)} 1 {x:0.###},{y:0.###}");
    }

    private async Task CompactNowAsync()
    {
        if (_chat == null || _run != null)
        {
            Trace.WriteLine($"PersonaBotView.CompactNowAsync: skipped (chat={_chat != null}, run active={_run != null})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.CompactNowAsync enter: chat {_chat.ChatId}, {_chat.ContextUsage}");
        if (_compactNow != null) _compactNow.IsEnabled = false;
        _send.IsEnabled = false;
        try
        {
            await _chat.CompactNowAsync(AddMessage, _lifetime.Token);
            Trace.WriteLine($"PersonaBotView.CompactNowAsync: compacted, now {_chat.ContextUsage}");
            SaveCurrentChat();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetime.IsCancellationRequested)
        {
            Trace.TraceWarning($"PersonaBotView.CompactNowAsync: compaction failed, {ex.GetType().Name}: {ex.Message}");
            AddMessage("Error", Loc.Format("Compaction failed: {0}", ex.Message));
        }
        finally
        {
            UpdateSendEnabled();
            UpdateContextRing(_chat.ContextUsage);
            Trace.WriteLine("PersonaBotView.CompactNowAsync exit");
        }
    }
}
