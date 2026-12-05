using System.Diagnostics;
using System.Numerics;
using Automaton.Core.Interfaces;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot.Mascot;

/// <summary>
/// The clickable side of Guide Me, over the whole window: the round Guide Me button at the desktop's bottom-right, and
/// the guide bot's bubble with real controls (what it says, option buttons, a text box, Done / I'm stuck, Close) that
/// follows the bot about. Everything else passes clicks through to the app.
/// </summary>
public sealed class GuideOverlay : Canvas
{
    private readonly Border _button;
    private readonly Border _bubble;
    private readonly TextBlock _words = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush("#F3F7FF"), FontSize = 14, FontWeight = FontWeight.SemiBold, MaxWidth = 330 };
    private readonly WrapPanel _options = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _input = new() { MinWidth = 220, MaxWidth = 290, PlaceholderText = Loc.Text("Type here…") };
    private readonly Avalonia.Controls.Primitives.ToggleButton _pen = new() { Padding = new Thickness(7, 5), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _clear = UiKit.TextButton(Loc.Text("Clear"), ButtonKind.Quiet, small: true);
    private readonly StackPanel _inputRow = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };

    /// <summary>The pen in the bubble was switched on (true) or off: draw on the desktop to show the guide something.</summary>
    public event Action<bool>? PenToggled;

    /// <summary>Clear was pressed: rub out the drawing.</summary>
    public event Action? ClearPressed;

    /// <summary>Shows whether the pen is on and whether there's a drawing to clear.</summary>
    public void ShowPen(bool on, bool hasDrawing)
    {
        _pen.IsChecked = on;
        _clear.IsVisible = hasDrawing;
    }
    private readonly WrapPanel _actions = new() { Margin = new Thickness(0, 8, 0, 0) };
    private Action<string>? _onText;

    /// <summary>The Guide Me button was pressed (while guiding, it's Stop).</summary>
    public event Action? GuideMePressed;

    private readonly TextBlock _buttonLabel = new()
    {
        TextAlignment = TextAlignment.Center, FontWeight = FontWeight.Bold, FontSize = 13, LineHeight = 14,
        Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    private bool? _guidingShown;

    /// <summary>The button as Guide Me (brand colours), or, while a session runs, a red Stop that ends it.</summary>
    public void ShowGuiding(bool guiding)
    {
        if (_guidingShown == guiding) return;
        _guidingShown = guiding;
        Trace.WriteLine($"GuideOverlay.ShowGuiding: {(guiding ? "Stop" : "Guide me")}");
        _buttonLabel.Text = guiding ? Loc.Text("Stop") : Loc.Text("Guide\nme");
        _button.Background = guiding
            ? new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#F87171"), 0), new GradientStop(Color.Parse("#DC2626"), 0.6), new GradientStop(Color.Parse("#991B1B"), 1) }
            }
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#2DD4BF"), 0), new GradientStop(Color.Parse("#4F8CFF"), 0.55), new GradientStop(Color.Parse("#A78BFA"), 1) }
            };
        _button.BorderBrush = Brush(guiding ? "#FECACA" : "#E9E4FF");
        ToolTip.SetTip(_button, guiding
            ? Loc.Text("Stop Guide Me: the bot stops and flies off. It remembers, so pressing Guide Me again soon carries on.")
            : Loc.Text("Guide Me: tell your bot what you want to do here, and it'll show you how, step by step."));
    }

    /// <summary>The bubble now says these words (to say them aloud).</summary>
    public event Action<string, string?>? BubbleShown;

    private Control? _mic;

    /// <summary>Puts a microphone button beside the text box (or takes it away with null).</summary>
    public void SetMic(Control? mic)
    {
        if (_mic != null) _inputRow.Children.Remove(_mic);
        _mic = mic;
        if (mic == null) return;
        mic.Margin = new Thickness(0, 0, 6, 0);
        mic.VerticalAlignment = VerticalAlignment.Center;
        _inputRow.Children.Insert(1, mic);
    }

    /// <summary>
    /// What the person said into the microphone: sent as if typed and Enter pressed (<paramref name="send"/>), or put in
    /// the box to check first. Ignored when the bubble has no box.
    /// </summary>
    public void Heard(string text, bool send)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_onText == null || string.IsNullOrWhiteSpace(text)) return;
        Trace.WriteLine($"GuideOverlay.Heard: {text.Length} chars, send={send}");
        if (!send)
        {
            _input.Text = string.IsNullOrWhiteSpace(_input.Text) ? text : _input.Text.TrimEnd() + " " + text;
            _input.CaretIndex = _input.Text.Length;
            _input.Focus();
            return;
        }
        var typed = string.IsNullOrWhiteSpace(_input.Text) ? text : _input.Text.TrimEnd() + " " + text;
        _input.Text = "";
        _onText(typed.Trim());
    }

    public GuideOverlay()
    {
        Trace.WriteLine("GuideOverlay: created");
        // A round button in the brand's teal-to-violet, "Guide me" on it.
        _button = new Border
        {
            Width = 64, Height = 64, CornerRadius = new CornerRadius(32), Child = _buttonLabel, Cursor = new Cursor(StandardCursorType.Hand),
            BorderThickness = new Thickness(2), BoxShadow = BoxShadows.Parse("0 6 18 0 #80000000"), IsVisible = false
        };
        ShowGuiding(false);
        _button.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Trace.WriteLine("GuideOverlay: Guide Me pressed");
            GuideMePressed?.Invoke();
        };
        _button.PointerEntered += (_, _) => _button.RenderTransform = new ScaleTransform(1.06, 1.06);
        _button.PointerExited += (_, _) => _button.RenderTransform = null;
        Children.Add(_button);

        // The bubble: the website's style, with controls.
        _input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(_input.Text) || _onText == null) return;
            e.Handled = true;
            var text = _input.Text.Trim();
            _input.Text = "";
            _onText(text);
        };
        var content = new StackPanel();
        content.Children.Add(_words);
        content.Children.Add(_options);
        // The text box with the pen beside it (draw on the screen to show the guide something) and Clear.
        _pen.Content = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(UiIcons.Draw), Stroke = Brush("#F3F7FF"), StrokeThickness = 1.8, Width = 18, Height = 18, Stretch = Stretch.Uniform
        };
        ToolTip.SetTip(_pen, Loc.Text("Draw on the screen to show me something (circle it, underline it, point at it). Press again to use the desktop."));
        _pen.IsCheckedChanged += (_, _) =>
        {
            Trace.WriteLine($"GuideOverlay: pen {(_pen.IsChecked == true ? "on" : "off")}");
            PenToggled?.Invoke(_pen.IsChecked == true);
        };
        _clear.IsVisible = false;
        _clear.Margin = new Thickness(6, 0, 0, 0);
        _clear.Click += (_, _) => ClearPressed?.Invoke();
        _inputRow.Children.Add(_pen);
        _inputRow.Children.Add(_input);
        _inputRow.Children.Add(_clear);
        content.Children.Add(_inputRow);
        content.Children.Add(_actions);
        _bubble = new Border
        {
            Child = content, Padding = new Thickness(14, 11), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#18213F"), 0), new GradientStop(Color.Parse("#0B1020"), 1) }
            },
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#2DD4BF"), 0), new GradientStop(Color.Parse("#4F8CFF"), 0.5), new GradientStop(Color.Parse("#A78BFA"), 1) }
            },
            BoxShadow = BoxShadows.Parse("0 8 22 0 #66000000"), IsVisible = false
        };
        Children.Add(_bubble);
    }

    /// <summary>Puts the Guide Me button at the bottom-right of <paramref name="desktop"/> (overlay coordinates), or hides it.</summary>
    public void PlaceButton(Rect? desktop)
    {
        _button.IsVisible = desktop is { Width: > 200, Height: > 150 };
        if (desktop is not { } d) return;
        SetLeft(_button, d.Right - _button.Width - 18);
        SetTop(_button, d.Bottom - _button.Height - 18);
    }

    /// <summary>The button's bounds (overlay coordinates) while it shows, for the helper bot to keep clear of.</summary>
    public Rect? ButtonBounds => _button.IsVisible ? new Rect(GetLeft(_button), GetTop(_button), _button.Width, _button.Height) : null;

    /// <summary>The button's centre (overlay coordinates), where the bot flies to when it's pressed.</summary>
    public Vector2 ButtonCentre => new((float)(GetLeft(_button) + _button.Width / 2), (float)(GetTop(_button) + _button.Height / 2));

    /// <summary>One choice in the bubble: its label, and what pressing it does.</summary>
    public sealed record Choice(string Label, Action Chosen, ButtonKind Kind = ButtonKind.Secondary);

    /// <summary>
    /// Shows the bubble: <paramref name="words"/>, option buttons, a text box when <paramref name="onText"/> is given
    /// (with <paramref name="placeholder"/>), and action buttons.
    /// </summary>
    public void ShowBubble(string words, IReadOnlyList<Choice>? options = null, Action<string>? onText = null,
        string? placeholder = null, IReadOnlyList<Choice>? actions = null, string? chatReply = null)
    {
        ArgumentNullException.ThrowIfNull(words);
        Trace.WriteLine($"GuideOverlay.ShowBubble: {words.Length} chars, {options?.Count ?? 0} option(s), text box={onText != null}, {actions?.Count ?? 0} action(s)");
        _words.Text = words;
        Fill(_options, options);
        Fill(_actions, actions);
        _onText = onText;
        _inputRow.IsVisible = onText != null;
        _input.PlaceholderText = placeholder ?? Loc.Text("Type here…");
        _bubble.IsVisible = true;
        if (onText != null) Dispatcher.UIThread.Post(() => _input.Focus(), DispatcherPriority.Input);
        BubbleShown?.Invoke(words, chatReply);
    }

    public void HideBubble()
    {
        _bubble.IsVisible = false;
        _onText = null;
    }

    internal static (IReadOnlyList<Choice> Options, Choice? Apply) QuestionChoices(
        QuestionRequest request, Action<string, IReadOnlyList<string>> answer)
    {
        var picked = new HashSet<string>(StringComparer.Ordinal);
        var options = request.Options.Select(option => new Choice(option.Label, () =>
        {
            if (!request.MultiSelect) answer(option.Label, [option.Label]);
            else if (!picked.Remove(option.Label)) picked.Add(option.Label);
        })).ToArray();
        var apply = request.MultiSelect
            ? new Choice(Loc.Text("OK"), () => { if (picked.Count > 0) answer(string.Join(", ", picked), picked.ToArray()); }, ButtonKind.Primary)
            : null;
        return (options, apply);
    }

    internal static void Fill(WrapPanel panel, IReadOnlyList<Choice>? choices)
    {
        panel.Children.Clear();
        panel.IsVisible = choices is { Count: > 0 };
        if (choices == null) return;
        foreach (var choice in choices)
        {
            var button = UiKit.TextButton(choice.Label, choice.Kind, small: true);
            button.Margin = new Thickness(0, 0, 6, 6);
            button.Click += (_, _) => choice.Chosen();
            panel.Children.Add(button);
        }
    }

    /// <summary>Keeps the bubble above (or below, near the top) a bot whose middle is at <paramref name="bot"/>, on the overlay.</summary>
    public void PlaceBubble(Vector2 bot, float botHeight)
    {
        if (!_bubble.IsVisible) return;
        _bubble.Measure(Size.Infinity);
        var size = _bubble.DesiredSize;
        var headTop = bot.Y - botHeight * 0.62f;
        var above = headTop - size.Height - 12 > 8;
        var top = above ? headTop - size.Height - 12 : bot.Y + botHeight * 0.55f;
        var left = Math.Clamp(bot.X - size.Width * 0.5, 8, Math.Max(8, Bounds.Width - size.Width - 8));
        SetLeft(_bubble, left);
        SetTop(_bubble, Math.Clamp(top, 8, Math.Max(8, Bounds.Height - size.Height - 8)));
    }

    private static SolidColorBrush Brush(string colour) => new(Color.Parse(colour));
}

/// <summary>
/// A Guide Me session: the open persona's bot flies to the Guide Me button, asks how it can help, starts a guide chat
/// with the person's answer, then shows the AI's guidance: it flies to and points at each thing to use (guide_point),
/// asks questions with options and free text (the question tool), offers to do a step (guide_offer), and says its
/// replies, all in its bubble. Implements <see cref="IGuide"/> for the guide tools, which call from a background thread.
/// </summary>
public sealed class GuideSession : IGuide
{
    private readonly MascotLayer _layer;
    private readonly GuideOverlay _overlay;
    private readonly PersonaBotView _view;
    private readonly MascotActor _bot;
    private (double X, double Y)? _pointAt;
    private TaskCompletionSource<GuideReply>? _waitingPoint;
    private bool _waitForClick;
    private bool _ended;
    private readonly AiFollow _ai;
    private bool _pointAtSwitch;
    private Action? _whenSwitched;

    /// <summary>The session ended (closed by the person, or its chat left).</summary>
    public event Action? Ended;

    /// <param name="request">What the person wants, when already known (a reply picked from the helper's remark); null to ask.</param>
    public GuideSession(MascotLayer layer, GuideOverlay overlay, PersonaBotView view, string? request = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(view);
        _layer = layer;
        _overlay = overlay;
        _view = view;
        var persona = view.CurrentPersona;
        var start = overlay.ButtonCentre;
        _bot = layer.Add(persona.Name, MascotTour.ModelFor(persona), new Vector2((float)layer.Bounds.Width + 120, start.Y - 160));
        _bot.Goal = Rest();
        Trace.WriteLine($"GuideSession: {persona.Name} guiding");
        _layer.Frame += OnFrame;
        _overlay.PenToggled += OnPenToggled;
        _overlay.ClearPressed += OnClearPressed;
        _overlay.ShowPen(_view.GuidePen, _view.HasDrawing);
        _view.PersonClickedDesktop += OnPersonClicked;
        _view.GuideSaid += OnGuideSaid;
        _view.GuideRunFinished += OnRunFinished;
        _view.GuideEnded += OnViewEnded;
        _view.ControlChanged += OnControlChanged;
        // Its voice: it says what's in its bubble (mouth moving), and listens through the bubble's microphone.
        _view.GuideBot = _bot;
        // When it does a step itself (Do it for me, or an accepted offer), it goes with the AI's pointer and acts it out.
        _ai = new AiFollow(layer, () => _view, () => _bot);
        _overlay.BubbleShown += OnBubbleShown;
        if (_view.Voice != null)
        {
            // The microphone (press, speak) and Live voice (a hands-free conversation) side by side.
            var mics = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
            mics.Children.Add(_view.MicButton(OnHeard, Loc.Text("Talk to me: press, speak, and I'll listen until you pause"), small: true));
            mics.Children.Add(_view.LiveButton("guide", OnLiveHeard, small: true));
            _overlay.SetMic(mics);
        }
        if (string.IsNullOrWhiteSpace(request))
        {
            AskHowToHelp();
            return;
        }
        // Already asked (a reply to the helper bot's remark): straight to work.
        Trace.WriteLine($"GuideSession: starting on a request of {request.Length} chars");
        _overlay.ShowBubble(Loc.Text("Let me have a look…"), actions: CloseOnly);
        _ = StartAsync(request);
    }

    private void OnBubbleShown(string words, string? chatReply)
    {
        // In Live voice the guide always speaks: it's a spoken conversation.
        if (_ended || !_view.VoicePreferences.SpeakGuide && !_view.IsLive("guide")) return;
        // Talking over it is answering it, as the bubble's microphone would.
        if (chatReply != null && _view.UsesHumanSpeech)
            _view.SayReply(chatReply, interrupt: true, "Guide Me", OnHeard,
                pendingStop: _view.VoicePreferences.SpeakGuide ? default : _view.LiveSpeechCancellation);
        else
            _view.Say(words, interrupt: true, "Guide Me", OnHeard);
    }

    private void OnHeard(string text)
    {
        if (_ended) return;
        _overlay.Heard(text, _view.VoicePreferences.SendWhatIsHeard);
    }

    /// <summary>What Live voice heard: always sent, as it's a conversation.</summary>
    private void OnLiveHeard(string text)
    {
        if (_ended) return;
        Trace.WriteLine($"GuideSession.OnLiveHeard: {text.Length} chars");
        _overlay.Heard(text, send: true);
    }

    private void OnPenToggled(bool on)
    {
        _view.GuidePen = on;
        _overlay.ShowPen(_view.GuidePen, _view.HasDrawing);
    }

    private void OnClearPressed()
    {
        _view.ClearDrawing();
        _overlay.ShowPen(_view.GuidePen, _view.HasDrawing);
    }

    /// <summary>What the person typed, with anything new they drew put into words for the guide.</summary>
    private string WithDrawing(string text) => _view.TakeNewDrawing() is { } drawing ? text + "\n\n" + drawing : text;

    /// <summary>Above the Guide Me button: where the bot waits when it isn't pointing.</summary>
    private Vector2 Rest()
    {
        var button = _overlay.ButtonCentre;
        return new Vector2(button.X - _bot.Height * 0.7f, button.Y - _bot.Height * 1.1f);
    }

    private IReadOnlyList<GuideOverlay.Choice> CloseOnly => [new(Loc.Text("Close"), () => End("closed by the person"), ButtonKind.Quiet)];

    private GuideOverlay.Choice CloseChoice => new(Loc.Text("Close"), () => End("closed by the person"), ButtonKind.Quiet);

    /// <summary>
    /// The Control switch is wrong for what's next: the bot flies to it, points at it, and says <paramref name="words"/>;
    /// as soon as the person changes it so that <paramref name="isRight"/>, <paramref name="then"/> carries on.
    /// </summary>
    private void AskForSwitch(string words, IReadOnlyList<GuideOverlay.Choice> actions, Func<bool> isRight, Action then)
    {
        Trace.WriteLine($"GuideSession.AskForSwitch: {words.Length} chars");
        _pointAtSwitch = true;
        _whenSwitched = () =>
        {
            if (!isRight()) return;
            Trace.WriteLine("GuideSession.AskForSwitch: the switch is right now; carrying on");
            StopAskingForSwitch();
            then();
        };
        _overlay.ShowBubble(words, actions: actions);
    }

    private void StopAskingForSwitch()
    {
        _pointAtSwitch = false;
        _whenSwitched = null;
    }

    private void OnControlChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_ended) _whenSwitched?.Invoke();
    });

    /// <summary>Where the Control switch is, in words, for the bubble.</summary>
    private string SwitchWhere => _view.ControlSwitchBounds(_layer) != null ? Loc.Text("the Control switch I'm pointing at") : Loc.Text("the Control switch in the toolbar");

    private void AskHowToHelp()
    {
        _overlay.ShowBubble(Loc.Text("How can I help you?"), onText: question =>
        {
            Trace.WriteLine($"GuideSession: asked {question.Length} chars");
            _overlay.ShowBubble(Loc.Text("Let me have a look…"), actions: CloseOnly);
            _ = StartAsync(question);
        }, placeholder: Loc.Text("e.g. How do I check out?"), actions: CloseOnly);
    }

    private async Task StartAsync(string question)
    {
        if (!await _view.StartGuideAsync(question, this))
        {
            _overlay.ShowBubble(Loc.Text("I can't guide you just now: the Linux computer isn't ready. Try again in a moment."), actions: CloseOnly);
        }
    }

    private void OnFrame(float dt)
    {
        if (_ended) return;
        var height = _bot.Height;
        if (_ai.Drive(_bot))
        {
            // Doing the step itself: with the AI's pointer (AiFollow), its bubble still beside it.
        }
        else if (_pointAtSwitch && _view.ControlSwitchBounds(_layer) is { } control)
        {
            // Just below the Control switch, pointing up at it.
            var centre = new Vector2((float)control.Center.X, (float)control.Center.Y);
            var spot = new Vector2((float)control.Right + height * 0.45f, (float)control.Bottom + height * 0.8f);
            spot.X = Math.Clamp(spot.X, height * 0.5f, Math.Max(height * 0.5f, (float)_layer.Bounds.Width - height * 0.5f));
            spot.Y = Math.Clamp(spot.Y, height * 0.7f, Math.Max(height * 0.7f, (float)_layer.Bounds.Height - height * 0.5f));
            _bot.Goal = spot;
            _bot.PointTarget = centre;
        }
        else if (_pointAt is { } at && _view.GuestToVisual(at.X, at.Y, _layer) is { } p)
        {
            // Beside the thing, on the side with more room, pointing at it.
            var target = new Vector2((float)p.X, (float)p.Y);
            var side = target.X > _layer.Bounds.Width * 0.6 ? -1 : 1;
            var spot = target + new Vector2(side * height * 0.95f, -height * 0.25f);
            spot.X = Math.Clamp(spot.X, height * 0.5f, Math.Max(height * 0.5f, (float)_layer.Bounds.Width - height * 0.5f));
            spot.Y = Math.Clamp(spot.Y, height * 0.7f, Math.Max(height * 0.7f, (float)_layer.Bounds.Height - height * 0.5f));
            _bot.Goal = spot;
            _bot.PointTarget = target;
        }
        else
        {
            _bot.Goal = Rest();
            _bot.PointTarget = null;
            _bot.LookAt = null;
        }
        _overlay.PlaceBubble(_bot.Position + new Vector2(0, _bot.Bob), height);
        _overlay.ShowPen(_view.GuidePen, _view.HasDrawing);
    }

    public Task<GuideReply> PointAsync(GuidePointRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var done = new TaskCompletionSource<GuideReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            if (_ended) { done.TrySetResult(new GuideReply(GuideOutcome.TimedOut)); return; }
            Trace.WriteLine($"GuideSession.PointAsync: at {request.X:0},{request.Y:0}, wait for click={request.WaitForClick}, {request.Options?.Count ?? 0} option(s)");
            _waitingPoint?.TrySetResult(new GuideReply(GuideOutcome.TimedOut));
            _waitingPoint = done;
            _waitForClick = request.WaitForClick;
            ShowStep(request, done);
        });
        return Wait(done, token, TimeSpan.FromMinutes(10), new GuideReply(GuideOutcome.TimedOut));
    }

    /// <summary>
    /// A pointing step: the bot at the thing to use, saying what to do, with the guide's clickable replies, Done, Do it
    /// for me and Close. If the person can't use the desktop (Control Off), it first points at the switch.
    /// </summary>
    private void ShowStep(GuidePointRequest request, TaskCompletionSource<GuideReply> done)
    {
        if (_ended || done.Task.IsCompleted) return;
        _pointAt = (request.X, request.Y);
        if (!_view.PersonMayAct)
        {
            AskForSwitch(Loc.Format("{0}\n\nYour Control is Off, so only I can use the desktop. Switch {1} to On or Shared to do it yourself, or shall I do it?", request.Say, SwitchWhere),
                [new(Loc.Text("Do it for me"), () => DoItFor(request, done, GuideOutcome.DoIt), ButtonKind.Primary),
                 new(Loc.Text("Complete the task"), () => DoItFor(request, done, GuideOutcome.CompleteTask)), CloseChoice],
                () => _view.PersonMayAct, () => ShowStep(request, done));
            return;
        }
        StopAskingForSwitch();
        var options = (request.Options ?? []).Select(o => new GuideOverlay.Choice(o, () => Finish(done, new GuideReply(GuideOutcome.Said, WithDrawing(o))))).ToList();
        _overlay.ShowBubble(request.Say, options,
            onText: text => Finish(done, new GuideReply(GuideOutcome.Said, WithDrawing(text))),
            placeholder: Loc.Text("Ask me, or tell me what happened"),
            actions: [new(Loc.Text("Done"), () => Finish(done, new GuideReply(GuideOutcome.Done)), ButtonKind.Primary),
                      new(Loc.Text("Do it for me"), () => DoItFor(request, done, GuideOutcome.DoIt)),
                      new(Loc.Text("Complete the task"), () => DoItFor(request, done, GuideOutcome.CompleteTask)),
                      CloseChoice]);
    }

    /// <summary>
    /// Do it for me: the bot does the step if Control lets it (Off or Shared); if it's On, the bot points at the switch
    /// and asks for Shared, carrying on as soon as it changes, or goes back to the step if the person would rather.
    /// </summary>
    private void DoItFor(GuidePointRequest request, TaskCompletionSource<GuideReply> done, GuideOutcome outcome)
    {
        if (_view.BotMayAct)
        {
            Finish(done, new GuideReply(outcome));
            return;
        }
        AskForSwitch(Loc.Format("Happy to, but your Control is On, so I can't touch the desktop. Switch {0} to Shared and I'll do it.", SwitchWhere),
            [new(Loc.Text("I'll do it myself"), () => ShowStep(request, done)), CloseChoice],
            () => _view.BotMayAct, () => Finish(done, new GuideReply(outcome)));
    }

    private void Finish(TaskCompletionSource<GuideReply> waiting, GuideReply reply)
    {
        if (!waiting.TrySetResult(reply)) return;
        StopAskingForSwitch();
        Trace.WriteLine($"GuideSession: step ended: {reply.Outcome}");
        if (ReferenceEquals(_waitingPoint, waiting)) _waitingPoint = null;
        _pointAt = null;
        _overlay.ShowBubble(reply.Outcome switch
        {
            GuideOutcome.Stuck => Loc.Text("Let me look again…"),
            GuideOutcome.DoIt => Loc.Text("On it, watch me…"),
            GuideOutcome.CompleteTask => Loc.Text("I’ll take it from here."),
            _ => Loc.Text("Got it…")
        }, actions: CloseOnly);
    }

    private void OnPersonClicked(double x, double y)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_waitingPoint is { } waiting && _waitForClick) Finish(waiting, new GuideReply(GuideOutcome.Clicked, null, x, y));
        });
    }

    // A question or offer in the bubble still waiting when the session ends: answered "unanswered" / "no" then, so a
    // task carrying on in the background (the person switched bots) isn't left waiting for its timeout.
    private TaskCompletionSource<QuestionResponse>? _pendingAnswer;
    private TaskCompletionSource<GuideOfferOutcome>? _pendingOffer;

    public Task<QuestionResponse> AskAsync(QuestionRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var answered = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAnswer = answered;
        Dispatcher.UIThread.Post(() =>
        {
            if (_ended) { answered.TrySetResult(QuestionResponse.Unanswered()); return; }
            Trace.WriteLine($"GuideSession.AskAsync: {request.Options.Count} option(s), multi={request.MultiSelect}");
            _pointAt = null;
            StopAskingForSwitch();
            void Answer(string text, IReadOnlyList<string> selected)
            {
                if (!answered.TrySetResult(new QuestionResponse { Answer = text, SelectedOptions = [.. selected] })) return;
                _overlay.ShowBubble(Loc.Text("Thanks\u2026"), actions: CloseOnly);
            }
            var (options, apply) = GuideOverlay.QuestionChoices(request, Answer);
            var actions = new List<GuideOverlay.Choice>();
            if (apply != null) actions.Add(apply);
            actions.Add(new(Loc.Text("Close"), () => End("closed by the person"), ButtonKind.Quiet));
            _overlay.ShowBubble(request.Question, options, text => Answer(WithDrawing(text), []), request.Options.Count > 0 ? Loc.Text("Or type your answer") : Loc.Text("Type your answer"), actions);
        });
        return Wait(answered, token, QuestionRequest.AnswerTimeout, QuestionResponse.Unanswered());
    }

    public Task<GuideOfferOutcome> OfferAsync(string step, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(step);
        var said = new TaskCompletionSource<GuideOfferOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOffer = said;
        Dispatcher.UIThread.Post(() =>
        {
            if (_ended) { said.TrySetResult(GuideOfferOutcome.Declined); return; }
            Trace.WriteLine("GuideSession.OfferAsync: offering a step");
            _pointAt = null;
            StopAskingForSwitch();
            void Answer(GuideOfferOutcome outcome)
            {
                if (!said.TrySetResult(outcome)) return;
                StopAskingForSwitch();
                _overlay.ShowBubble(outcome switch
                {
                    GuideOfferOutcome.DoStep => Loc.Text("On it, watch me…"),
                    GuideOfferOutcome.CompleteTask => Loc.Text("I’ll take it from here."),
                    _ => Loc.Text("OK, I'll show you…")
                }, actions: CloseOnly);
            }
            void No() => Answer(GuideOfferOutcome.Declined);
            void Accept(GuideOfferOutcome outcome)
            {
                if (_view.BotMayAct) { Answer(outcome); return; }
                AskForSwitch(Loc.Format("Happy to, but your Control is On, so I can't touch the desktop. Switch {0} to Shared and I'll do it.", SwitchWhere),
                    [new(Loc.Text("I'll do it myself"), No), CloseChoice], () => _view.BotMayAct, () => Answer(outcome));
            }
            _overlay.ShowBubble(Loc.Format("Shall I {0} for you, or will you?", step), actions:
            [
                new(Loc.Text("You do it"), () => Accept(GuideOfferOutcome.DoStep), ButtonKind.Primary),
                new(Loc.Text("Complete the task"), () => Accept(GuideOfferOutcome.CompleteTask)),
                new(Loc.Text("I'll do it"), No),
                CloseChoice
            ]);
        });
        return Wait(said, token, TimeSpan.FromMinutes(5), GuideOfferOutcome.Declined);
    }

    /// <summary>A reply from the bot: shown in the bubble, with a box to ask more.</summary>
    private void OnGuideSaid(string text)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_ended || _waitingPoint != null) return;
            _pointAt = null;
            StopAskingForSwitch();
            ShowReply(text);
        });
    }

    private void ShowReply(string text) =>
        _overlay.ShowBubble(text.Length > 400 ? text[..399] + "…" : text, onText: more =>
        {
            _overlay.ShowBubble(Loc.Text("Let me have a look…"), actions: CloseOnly);
            _view.ContinueGuide(more);
        }, placeholder: Loc.Text("Ask something else"), actions: [new(Loc.Text("End help"), () => End("finished"), ButtonKind.Primary)],
            chatReply: text);

    private void OnRunFinished() => Dispatcher.UIThread.Post(() =>
    {
        if (_ended) return;
        _pointAt = null;
        _waitingPoint?.TrySetResult(new GuideReply(GuideOutcome.TimedOut));
        _waitingPoint = null;
    });

    private void OnViewEnded() => Dispatcher.UIThread.Post(() => End("the guide chat was left"));

    /// <summary>Waits for <paramref name="source"/>, giving <paramref name="fallback"/> after <paramref name="timeout"/>; cancelling the run cancels it.</summary>
    private static async Task<T> Wait<T>(TaskCompletionSource<T> source, CancellationToken token, TimeSpan timeout, T fallback)
    {
        using var registration = token.Register(() => source.TrySetCanceled(token));
        var finished = await Task.WhenAny(source.Task, Task.Delay(timeout, token)).ConfigureAwait(false);
        if (finished == source.Task) return await source.Task.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        source.TrySetResult(fallback);
        return await source.Task.ConfigureAwait(false);
    }

    /// <summary>Ends the session: the bubble closes, the bot flies off, and the view's guide session ends.</summary>
    public void End(string why)
    {
        if (_ended) return;
        _ended = true;
        Trace.WriteLine($"GuideSession.End: {why}");
        _layer.Frame -= OnFrame;
        _overlay.PenToggled -= OnPenToggled;
        _overlay.ClearPressed -= OnClearPressed;
        _view.PersonClickedDesktop -= OnPersonClicked;
        _view.GuideSaid -= OnGuideSaid;
        _view.GuideRunFinished -= OnRunFinished;
        _view.GuideEnded -= OnViewEnded;
        _view.ControlChanged -= OnControlChanged;
        StopAskingForSwitch();
        _overlay.BubbleShown -= OnBubbleShown;
        _ai.Dispose();
        _overlay.SetMic(null);
        _view.StopSaying();
        _view.GuideBot = null;
        _bot.VoiceLevel = 0;
        _waitingPoint?.TrySetResult(new GuideReply(GuideOutcome.TimedOut));
        _pendingAnswer?.TrySetResult(QuestionResponse.Unanswered());
        _pendingOffer?.TrySetResult(GuideOfferOutcome.Declined);
        _overlay.HideBubble();
        _view.EndGuide(why);
        _bot.Goal = null;
        _bot.PointTarget = null;
        _ = FlyOffAsync();
        Ended?.Invoke();
    }

    private async Task FlyOffAsync()
    {
        await _bot.FlyTo(new Vector2((float)_layer.Bounds.Width + 160, _bot.Position.Y - 120));
        _layer.Remove(_bot);
    }
}
