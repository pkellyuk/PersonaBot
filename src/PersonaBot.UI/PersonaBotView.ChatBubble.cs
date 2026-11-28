using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>Where the minimised chat's bot sits and which way its bubbles grow, for a body of a given size.</summary>
public static class ChatBubbleLayout
{
    public const double BotSize = 64;

    /// <summary>Speech bubbles go below the bot when there is less room than this above it.</summary>
    public const double RoomAbove = 220;

    /// <summary>
    /// The bot's box from its position, stored like the floating chat's as shares (0-1) of the free space; its
    /// bubbles line up on the side nearer the middle and grow away from the nearer edge, so they stay on screen.
    /// </summary>
    public static (Rect Bot, bool AlignRight, bool BubblesBelow) Place(Size body, double x, double y)
    {
        var freeX = Math.Max(0, body.Width - BotSize);
        var freeY = Math.Max(0, body.Height - BotSize);
        var left = Math.Clamp(double.IsFinite(x) ? x : .97, 0, 1) * freeX;
        var top = Math.Clamp(double.IsFinite(y) ? y : .9, 0, 1) * freeY;
        return (new Rect(left, top, BotSize, BotSize), left + BotSize / 2 > body.Width / 2, top < RoomAbove);
    }

    /// <summary>The stored shares for a bot whose top-left corner has been dragged to <paramref name="topLeft"/>.</summary>
    public static (double X, double Y) FromTopLeft(Size body, Point topLeft)
    {
        var freeX = Math.Max(0, body.Width - BotSize);
        var freeY = Math.Max(0, body.Height - BotSize);
        return (freeX > 0 ? Math.Clamp(topLeft.X / freeX, 0, 1) : 0, freeY > 0 ? Math.Clamp(topLeft.Y / freeY, 0, 1) : 0);
    }

    /// <summary>What a speech bubble shows of a reply: the start of it, on a few lines.</summary>
    public static string Excerpt(string text, int limit = 220)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (limit < 20) throw new ArgumentOutOfRangeException(nameof(limit));
        var flat = string.Join(' ', text.Replace("**", "").Replace("`", "").Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length <= limit) return flat;
        var cut = flat.LastIndexOf(' ', limit - 1);
        return flat[..(cut > limit / 2 ? cut : limit - 1)] + "…";
    }
}

/// <summary>
/// The floating chat minimised to the PersonaBot bot: just the bot's head, wherever it is dragged, with its replies
/// popping up beside it as speech bubbles (and what it is doing, faintly, while it works). Clicking the bot opens a
/// small message bubble; double-clicking it, or ↗, opens the chat again.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>How long a speech bubble stays, and how many show at once.</summary>
    private static readonly TimeSpan SpeechLifetime = TimeSpan.FromSeconds(25);
    private const int MaxSpeech = 3;

    private Border? _chatBubble;
    private readonly StackPanel _speech = new() { Spacing = 6 };
    private readonly Border _workingSpeech = new() { IsVisible = false };
    private Border? _quickInput;
    private readonly TextBox _quickPrompt = new() { Watermark = Loc.Text("Message the bot…"), MinWidth = 220, MaxWidth = 300, FontSize = 13, AcceptsReturn = false };
    private Control? _botFace;
    private Point? _botPress;
    private Rect _botPressBounds;
    private bool _botDragged;

    private bool ChatMinimised => ChatFloats && _settings.ChatMinimized;

    /// <summary>The "–" in the floating chat's title bar.</summary>
    private Button BuildMinimiseButton()
    {
        var minimise = UiKit.IconButton(UiIcons.Minus, Loc.Text("Minimise"), small: true);
        ToolTip.SetTip(minimise, Loc.Text("Minimise the chat to the bot: its replies show as speech bubbles, and clicking it lets you send a message"));
        minimise.Click += (_, _) =>
        {
            Trace.WriteLine("PersonaBotView.BuildMinimiseButton: Minimise clicked");
            SetChatMinimised(true);
        };
        return minimise;
    }

    private void SetChatMinimised(bool minimised)
    {
        Trace.WriteLine($"PersonaBotView.SetChatMinimised enter: {minimised} (was {_settings.ChatMinimized}, floats={ChatFloats})");
        _settings.ChatMinimized = minimised;
        if (!minimised) { CloseQuickInput(); _speech.Children.Clear(); }
        ApplyChatLayout();
        SaveChatPreferences();
        if (!minimised) _prompt.Focus();
        Trace.WriteLine($"PersonaBotView.SetChatMinimised exit: minimised={ChatMinimised}");
    }

    /// <summary>Built once: the speech column, the message bubble and the bot.</summary>
    private Border BuildChatBubble()
    {
        if (_chatBubble != null)
        {
            Trace.WriteLine("PersonaBotView.BuildChatBubble: already built, reusing it");
            return _chatBubble;
        }
        Trace.WriteLine("PersonaBotView.BuildChatBubble enter");
        var face = new Border
        {
            Width = ChatBubbleLayout.BotSize, Height = ChatBubbleLayout.BotSize, CornerRadius = new CornerRadius(16), ClipToBounds = true,
            BoxShadow = BoxShadows.Parse("0 4 14 0 #99000000"), Cursor = new Cursor(StandardCursorType.Hand),
            Child = BrandMarks.Head() is { } head ? new Image { Source = head, Stretch = Stretch.UniformToFill } : new TextBlock { Text = "🤖", FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        ToolTip.SetTip(face, Loc.Text("Click to message the bot · double-click to open the chat · drag to move"));
        face.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(face).Properties.IsLeftButtonPressed || _layoutBody == null) return;
            if (e.ClickCount >= 2)
            {
                Trace.WriteLine("PersonaBotView.BuildChatBubble: bot double-clicked, opening the chat");
                e.Handled = true; SetChatMinimised(false); return;
            }
            _botPress = e.GetPosition(_layoutBody); _botPressBounds = ChatBubbleLayout.Place(ChatOverlaySize, _settings.ChatBubbleX, _settings.ChatBubbleY).Bot;
            _botDragged = false; e.Pointer.Capture(face); e.Handled = true;
        };
        face.PointerMoved += (_, e) =>
        {
            if (_botPress is not { } start || _layoutBody == null) return;
            var delta = e.GetPosition(_layoutBody) - start;
            if (!_botDragged && Math.Abs(delta.X) + Math.Abs(delta.Y) < 5) return;
            _botDragged = true;
            (_settings.ChatBubbleX, _settings.ChatBubbleY) = ChatBubbleLayout.FromTopLeft(ChatOverlaySize, _botPressBounds.TopLeft + delta);
            PlaceChatBubble(); e.Handled = true;
        };
        face.PointerReleased += (_, e) =>
        {
            if (_botPress == null) return;
            _botPress = null; e.Pointer.Capture(null); e.Handled = true;
            if (_botDragged)
            {
                Trace.WriteLine($"PersonaBotView.BuildChatBubble: bot dragged to ({_settings.ChatBubbleX:0.00}, {_settings.ChatBubbleY:0.00})");
                PlaceChatBubble(); SaveChatPreferences(); return;
            }
            Trace.WriteLine($"PersonaBotView.BuildChatBubble: bot clicked, message bubble open={_quickInput is { IsVisible: true }}");
            if (_quickInput is { IsVisible: true }) CloseQuickInput(); else OpenQuickInput();
        };
        face.PointerCaptureLost += (_, _) => { if (_botPress != null) { _botPress = null; if (_botDragged) { PlaceChatBubble(); SaveChatPreferences(); } } };
        _botFace = face;

        _quickPrompt.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseQuickInput(); }
            else if (e.Key == Key.Enter) { e.Handled = true; await SendQuickAsync(); }
        };
        var send = UiKit.Kind(new Button(), ButtonKind.Primary);
        UiKit.SetIcon(send, UiIcons.Send, small: true, filled: true, colour: "ON_ACCENT");
        ToolTip.SetTip(send, Loc.Text("Send (Enter)"));
        send.Click += async (_, _) => await SendQuickAsync();
        var open = UiKit.IconButton(UiIcons.OpenOut, Loc.Text("Open the chat"), small: true);
        open.Click += (_, _) =>
        {
            Trace.WriteLine("PersonaBotView.BuildChatBubble: Open the chat clicked");
            SetChatMinimised(false);
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(_quickPrompt); row.Children.Add(send); row.Children.Add(open);
        _quickInput = SpeechShape(row, "#1B2B4A", "#4F8CFF");
        _quickInput.IsVisible = false;

        _workingSpeech.Child = new TextBlock { FontSize = 12, FontStyle = FontStyle.Italic, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
        var column = new StackPanel { Spacing = 8 };
        _chatBubble = new Border { Child = column, ClipToBounds = true, ZIndex = 2 };
        Trace.WriteLine("PersonaBotView.BuildChatBubble exit");
        return _chatBubble;
    }

    /// <summary>A rounded speech bubble.</summary>
    private Border SpeechShape(Control content, string background, string? border = null) => new()
    {
        Child = content, Background = Brush(background), BorderBrush = border == null ? null : Brush(border), BorderThickness = new Thickness(border == null ? 0 : 1),
        CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 8), MaxWidth = 320, BoxShadow = BoxShadows.Parse("0 3 10 0 #80000000")
    };

    // Which way the bubbles are arranged now (null before the first placing).
    private bool? _bubblesRight, _bubblesBelow;

    /// <summary>
    /// Puts the bot where it was left; the bubbles line up beside it and grow into the room there is. While the bot
    /// is being dragged only its position changes: rearranging would take the bot out of the window and back, which
    /// drops the drag (Avalonia releases pointer capture from a detached control). They rearrange on release.
    /// </summary>
    private void PlaceChatBubble()
    {
        if (_chatBubble == null || _layoutBody == null || _botFace == null || _quickInput == null) return;
        var size = ChatOverlaySize;
        if (size.Width <= 0 || size.Height <= 0) return;
        var (bot, right, below) = ChatBubbleLayout.Place(size, _settings.ChatBubbleX, _settings.ChatBubbleY);
        var dragging = _botPress != null;
        if (dragging && _bubblesRight is { } keptRight && _bubblesBelow is { } keptBelow) (right, below) = (keptRight, keptBelow);
        else if (right != _bubblesRight || below != _bubblesBelow || _chatBubble.Child is StackPanel { Children.Count: 0 })
        {
            Trace.WriteLine($"PersonaBotView.PlaceChatBubble: bubbles {(below ? "below" : "above")}, {(right ? "right" : "left")}-aligned");
            var align = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            var column = (StackPanel)_chatBubble.Child!;
            column.Children.Clear();
            _speech.HorizontalAlignment = _quickInput.HorizontalAlignment = _workingSpeech.HorizontalAlignment = _botFace.HorizontalAlignment = align;
            foreach (var bubble in _speech.Children.OfType<Control>()) bubble.HorizontalAlignment = align;
            Control[] order = below ? [_botFace, _quickInput, _workingSpeech, _speech] : [_speech, _workingSpeech, _quickInput, _botFace];
            foreach (var part in order) column.Children.Add(part);
            _chatBubble.HorizontalAlignment = align;
            _chatBubble.VerticalAlignment = below ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            (_bubblesRight, _bubblesBelow) = (right, below);
        }
        foreach (var bubble in _speech.Children.OfType<Control>()) bubble.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _chatBubble.Margin = new Thickness(right ? 0 : bot.X, below ? bot.Y : 0, right ? size.Width - bot.Right : 0,
            below ? _layoutBody.Bounds.Height - size.Height : _layoutBody.Bounds.Height - bot.Bottom);
    }

    private void OpenQuickInput()
    {
        if (_quickInput == null)
        {
            Trace.WriteLine("PersonaBotView.OpenQuickInput: bubble not built, nothing to open");
            return;
        }
        Trace.WriteLine("PersonaBotView.OpenQuickInput: opening the message bubble");
        _quickInput.IsVisible = true;
        Dispatcher.UIThread.Post(() => _quickPrompt.Focus(), DispatcherPriority.Loaded);
    }

    private void CloseQuickInput()
    {
        if (_quickInput is { IsVisible: true }) Trace.WriteLine("PersonaBotView.CloseQuickInput: closing the message bubble");
        if (_quickInput != null) _quickInput.IsVisible = false;
    }

    /// <summary>Sends through the chat's own composer, so queueing, pausing and attachments behave as there.</summary>
    private async Task SendQuickAsync()
    {
        var text = _quickPrompt.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            Trace.WriteLine("PersonaBotView.SendQuickAsync: empty message, nothing sent");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SendQuickAsync enter: {text.Length} characters");
        var draft = _prompt.Text;
        _prompt.Text = text;
        // SendAsync takes the text from the composer before it first awaits; when the bot is idle it then runs the
        // whole task, so the bubble must not wait for it: it clears and closes as soon as the message is handed over.
        var sending = SendAsync();
        if (!string.IsNullOrEmpty(_prompt.Text) && _prompt.Text == text)
        {
            // Not taken (the desktop is starting, or another chat is opening): keep it in the bubble.
            Trace.WriteLine("PersonaBotView.SendQuickAsync: composer did not take the message, kept in the bubble");
            _prompt.Text = draft;
            ShowSpeech("You", Loc.Text("Not sent yet: wait a moment and try again."));
            await sending;
            Trace.WriteLine("PersonaBotView.SendQuickAsync exit: not sent");
            return;
        }
        _prompt.Text = draft;
        _quickPrompt.Text = "";
        CloseQuickInput();
        ShowSpeech("You", text);
        try
        {
            await sending;
            Trace.WriteLine("PersonaBotView.SendQuickAsync exit: sent");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Trace.TraceWarning($"PersonaBotView.SendQuickAsync: {ex.Message}"); }
    }

    /// <summary>A reply (or the person's own message) as a speech bubble beside the bot, for a while.</summary>
    private void ShowSpeech(string role, string text)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(text);
        if (!ChatMinimised || string.IsNullOrWhiteSpace(text)) return;
        Trace.WriteLine($"PersonaBotView.ShowSpeech: {role}, {text.Length} chars, {_speech.Children.Count} already showing");
        var mine = role == "You";
        var words = new TextBlock { Text = ChatBubbleLayout.Excerpt(text), TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Brush(role == "Error" ? "#FECACA" : "#F3F7FF") };
        var bubble = SpeechShape(words, mine ? "#2C5EE8" : role == "Error" ? "#4A1F28" : "#1B263B", mine ? null : "#2A3853");
        bubble.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(bubble, mine ? Loc.Text("Your message") : Loc.Text("Click to open the chat"));
        bubble.PointerPressed += (_, e) =>
        {
            if (!mine)
            {
                Trace.WriteLine("PersonaBotView.ShowSpeech: speech bubble clicked, opening the chat");
                e.Handled = true; SetChatMinimised(false);
            }
        };
        _speech.Children.Add(bubble);
        while (_speech.Children.Count > MaxSpeech) _speech.Children.RemoveAt(0);
        PlaceChatBubble();
        DispatcherTimer.RunOnce(() => { _speech.Children.Remove(bubble); }, mine ? TimeSpan.FromSeconds(6) : SpeechLifetime);
    }

    /// <summary>While the bot works, what it is doing shows faintly beside it.</summary>
    private void ShowWorkingSpeech(string? activity)
    {
        if (_workingSpeech.Child is not TextBlock line) return;
        var working = _run != null && !string.IsNullOrWhiteSpace(activity);
        line.Text = working ? "… " + ActivityText.Cap(activity!) : "";
        _workingSpeech.IsVisible = working && ChatMinimised;
    }
}
