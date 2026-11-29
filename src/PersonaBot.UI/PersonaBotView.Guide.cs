using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Guide Me, the view's side (PersonaBot.Core/Guide.cs has the tools). A guide session runs in a chat of its own
/// ("Guide: …"), with the chat in guide mode; pressing Guide Me again soon after carries on in the same chat, so the
/// guide remembers. The Control switch stays the person's: the guide never changes it, and whatever shows the guide
/// (the 3D bot, Mascot/GuideSession) points at it when it's wrong for a step. It is also given the screen-to-window
/// mapping, the person's clicks on the desktop, and the bot's replies.
/// </summary>
public sealed partial class PersonaBotView
{
    private bool _guiding;

    /// <summary>The person pressed on the desktop (guest screen pixels): a guide waiting for a click hears it.</summary>
    public event Action<double, double>? PersonClickedDesktop;

    /// <summary>The bot said something in a guide session (each reply as it comes).</summary>
    public event Action<string>? GuideSaid;

    /// <summary>A guide session's run ended (the bot finished, was stopped, or failed).</summary>
    public event Action? GuideRunFinished;

    /// <summary>The guide session ended (closed, replaced, or its chat left): whatever shows the guide goes.</summary>
    public event Action? GuideEnded;

    /// <summary>A guide session is open in this view.</summary>
    public bool Guiding => _guiding;

    /// <summary>Guide Me can start: a machine is up, its chats are open, and nothing is being switched or closed.</summary>
    // The holding screen has no input of its own, but the machine is up, so a guide can still start from it.
    public bool CanGuide => _tools != null && _chatStore != null && (_humanComputer != null || _holdingChatScreen) && !_booting && !_closing && !_switchingChat;

    /// <summary>A point on the desktop (guest screen pixels) in <paramref name="to"/>'s coordinates, or null when the desktop isn't showing.</summary>
    public Point? GuestToVisual(double x, double y, Visual to)
    {
        ArgumentNullException.ThrowIfNull(to);
        if (!_screen.IsEffectivelyVisible || _screen.GuestSize.Width < 1 || _screen.Bounds.Width < 1) return null;
        var view = DesktopSurface.ToView(new Point(x, y), _screen.Bounds.Size, _screen.GuestSize);
        return _screen.TranslatePoint(view, to);
    }

    /// <summary>The desktop view's bounds in <paramref name="to"/>'s coordinates (where the Guide Me button sits), or null when it isn't showing.</summary>
    public Rect? DesktopBounds(Visual to)
    {
        ArgumentNullException.ThrowIfNull(to);
        if (!_screen.IsEffectivelyVisible || _screen.Bounds.Width < 1) return null;
        return _screen.TranslatePoint(default, to) is { } topLeft ? new Rect(topLeft, _screen.Bounds.Size) : null;
    }

    /// <summary>How long a guide chat is carried on by the next Guide Me, rather than a new one started.</summary>
    public static readonly TimeSpan GuideMemory = TimeSpan.FromHours(12);

    /// <summary>The person can use the desktop now (Control On or Shared).</summary>
    public bool PersonMayAct => PersonCanUseDesktop;

    /// <summary>The bots can use the desktop now (Control Off or Shared).</summary>
    public bool BotMayAct => _phoneControl == null && !BotsMustNotTouch;

    /// <summary>The Control switch changed.</summary>
    public event Action? ControlChanged;

    /// <summary>The Control switch's bounds in <paramref name="to"/>'s coordinates, or null when it isn't showing.</summary>
    public Rect? ControlSwitchBounds(Visual to)
    {
        ArgumentNullException.ThrowIfNull(to);
        if (_controlSwitch is not { IsEffectivelyVisible: true } control || control.Bounds.Width < 1) return null;
        return control.TranslatePoint(default, to) is { } topLeft ? new Rect(topLeft, control.Bounds.Size) : null;
    }

    /// <summary>The newest guide chat used within <see cref="GuideMemory"/>, to carry on in; null for none.</summary>
    private SavedChat? RecentGuideChat() => _chatStore?.Chats
        .Where(c => c.Title.StartsWith("Guide: ", StringComparison.Ordinal) && DateTimeOffset.UtcNow - c.Updated < GuideMemory)
        .OrderByDescending(c => c.Updated)
        .FirstOrDefault();

    /// <summary>
    /// Starts a guide session for <paramref name="question"/>: the recent guide chat carried on (so the guide remembers),
    /// or a new "Guide: …" chat, in guide mode, <paramref name="guide"/> on screen for the bot's pointing and questions,
    /// and the question sent. The Control switch is left as the person has it. Returns false when Guide Me can't start now.
    /// </summary>
    public async Task<bool> StartGuideAsync(string question, IGuide guide, bool useMainDisplay = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(guide);
        Trace.WriteLine($"PersonaBotView.StartGuideAsync enter: {question.Length} chars, can guide={CanGuide}, persona {_persona.Id}");
        if (!CanGuide)
        {
            Trace.WriteLine("PersonaBotView.StartGuideAsync exit: not now");
            return false;
        }
        EndGuide("a new guide session");
        // What the person drew to show the guide stays on screen across the new chat, and goes with the question.
        var strokes = _screen.Strokes.Select(s => (IReadOnlyList<Point>)s.ToList()).ToList();
        var drawn = strokes.Count > 0 ? _screen.ExportAnnotatedPng() : null;
        var pen = _screen.Annotating;
        var recent = RecentGuideChat();
        Trace.WriteLine($"PersonaBotView.StartGuideAsync: {(recent == null ? "a new guide chat" : $"carrying on guide chat {recent.Id} (\"{recent.Title}\", {recent.Updated:HH:mm})")}");
        if (recent == null || recent.Id != _chatStore?.ActiveId) await SwitchChatAsync(recent?.Id);
        if (strokes.Count > 0) _screen.SetAnnotations(strokes);
        _screen.Annotating = pen;
        if (_chatStore?.ActiveId is not { } chatId || _chat == null || _tools == null)
        {
            Trace.TraceWarning("PersonaBotView.StartGuideAsync exit: no chat to guide in");
            return false;
        }
        // A guide shows the person their own desktop when asked to, or when this chat's screen hasn't started (as it
        // did before the holding screen), so the person sees what the guide points at.
        if ((useMainDisplay && _botScreen != null) || _holdingChatScreen) ShowScreen(null);
        if (recent == null) _chatStore.Rename(chatId, GuideRules.ChatTitle(question));
        else _chat.QueueInstruction("The person pressed Guide Me again with a new request. This is the same guide chat as before, so use what you already know about them and what they were doing.");
        RefreshChatList();
        _guiding = true;
        _chat.Guide = true;
        _tools.Guide = guide;
        _tools.GuideActive = true;
        _tools.GuideChatId = chatId;
        // The bot looks, points and asks, at the screen they have on show; Control stays as they have it.
        UpdateGuideScreen(announce: true);
        SetStatus(Loc.Text("Guide Me: the bot will show you what to do."));
        Trace.WriteLine($"PersonaBotView.StartGuideAsync: chat {chatId} is a guide session, drawing {(drawn == null ? "none" : strokes.Count + " strokes")}");
        if (TakeNewDrawing() is { } drawing) _chat.QueueInstruction(drawing);
        _ = StartRunAsync(question, drawn);
        Trace.WriteLine("PersonaBotView.StartGuideAsync exit");
        return true;
    }

    /// <summary>
    /// A guide looks at the screen the person has on show (theirs or the bot's), and is told which; called at the start
    /// and whenever the screen on show changes.
    /// </summary>
    private void UpdateGuideScreen(bool announce)
    {
        if (_tools == null) return;
        var main = _botScreen == null;
        var changed = _tools.GuideOnMainDisplay != main;
        _tools.GuideOnMainDisplay = main;
        if (!_guiding || _chat == null || (!announce && !changed)) return;
        Trace.WriteLine($"PersonaBotView.UpdateGuideScreen: the person is looking at {(main ? "the main display" : "the bot's own screen")}");
        _chat.QueueInstruction(GuideRules.ScreenNote(main, _persona.Name));
    }

    /// <summary>Asks the guide something more in the same session (the person typed in the guide's bubble after a reply).</summary>
    public void ContinueGuide(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!_guiding || _chat == null)
        {
            Trace.WriteLine("PersonaBotView.ContinueGuide: no guide session");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ContinueGuide: {text.Length} chars, running={_run != null}");
        var drawing = TakeNewDrawing();
        if (_run != null) { _chat.QueueInstruction(drawing == null ? text : text + "\n\n" + drawing); return; }
        if (drawing != null) _chat.QueueInstruction(drawing);
        _ = StartRunAsync(text, drawing != null && _screen.HasAnnotations ? _screen.ExportAnnotatedPng() : null);
    }

    private string? _drawingSent;

    /// <summary>
    /// The person's pen for showing the guide something: on, they draw on the live desktop (no freeze) with a crayon
    /// pointer; off, they use it again.
    /// </summary>
    public bool GuidePen
    {
        get => _screen.Annotating;
        set
        {
            Trace.WriteLine($"PersonaBotView.GuidePen: {value}");
            _pendingHover = null;
            _screen.Annotating = value || _draw.IsChecked == true;
            UpdateDesktopHint();
        }
    }

    /// <summary>Whether anything is drawn on the desktop.</summary>
    public bool HasDrawing => _screen.HasAnnotations;

    /// <summary>Rubs out the drawing.</summary>
    public void ClearDrawing()
    {
        _screen.ClearAnnotations();
        _drawingSent = null;
    }

    /// <summary>
    /// The drawing in words for the guide (GuideDrawing), if it's new since it was last told; null when there's nothing new.
    /// </summary>
    public string? TakeNewDrawing()
    {
        var described = GuideDrawing.Describe(_screen.Strokes.Select(s => (IReadOnlyList<(double X, double Y)>)s.Select(p => (p.X, p.Y)).ToList()).ToList());
        if (described == null || described == _drawingSent) return null;
        _drawingSent = described;
        Trace.WriteLine($"PersonaBotView.TakeNewDrawing: {_screen.Strokes.Count} strokes described ({described.Length} chars)");
        return described;
    }

    /// <summary>Drawing started or stopped: the pointer follows (a crayon while drawing).</summary>
    private void OnAnnotatingChanged(bool drawing) => UpdateDesktopCursor();

    /// <summary>Ends the guide session: the bot stops, its guide goes, and the person keeps the desktop.</summary>
    /// <param name="keepWorking">
    /// The person switched to another bot while the guide's bot was mid-task: the session ends (the bubble and the
    /// guide's bot go) but the task carries on, in the background, with the bot told the guide has ended.
    /// </param>
    public void EndGuide(string why, bool keepWorking = false)
    {
        if (!_guiding) return;
        Trace.WriteLine($"PersonaBotView.EndGuide: {why}{(keepWorking ? "; its task carries on" : "")}");
        _guiding = false;
        if (keepWorking && _chat != null) _chat.QueueInstruction(GuideRules.EndedButCarryOn);
        else _run?.Cancel();
        if (_chat != null) _chat.Guide = false;
        if (_tools != null)
        {
            _tools.Guide = null;
            _tools.GuideActive = false;
            _tools.GuideChatId = null;
        }
        _screen.ClearAiMarks();
        GuidePen = false;
        _drawingSent = null;
        GuideEnded?.Invoke();
    }

    /// <summary>Tells the guide the Control switch changed.</summary>
    private void NoteControlChanged() => ControlChanged?.Invoke();

    /// <summary>Tells a waiting guide the person clicked the desktop.</summary>
    private void NotePersonClicked(double x, double y)
    {
        if (!_guiding) return;
        PersonClickedDesktop?.Invoke(x, y);
    }

    /// <summary>A live reply from the bot in a guide session goes to the guide's bubble.</summary>
    private void NoteGuideSaid(string role, string text)
    {
        if (_guiding && role == "Error") _companionGuide?.Failed();
        if (!_guiding || role != "PersonaBot" || string.IsNullOrWhiteSpace(text)) return;
        GuideSaid?.Invoke(text);
    }

    private void NoteGuideRunFinished()
    {
        if (!_guiding) return;
        Trace.WriteLine("PersonaBotView.NoteGuideRunFinished");
        GuideRunFinished?.Invoke();
    }
}
