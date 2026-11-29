using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// Who may use the desktop, in three modes. "Off": the bots have it, and the person watches. "On": the person
/// has it and the bots may look but not touch (GuestTools refuses their mouse and keyboard, and the running bot
/// is told to end its turn), as Automaton does with its VPS. "Shared": both use it at once; the bots carry on
/// and are told the person may click and type too. Each action still runs whole, one at a time, so a click or
/// a typed word is never cut into by the other. Going back to "Off" from "On" tells the chat a bot was working
/// in to carry on. Styled like VRX's "Controllers Off | On" switch: a small caption over a pill of segments,
/// the chosen one filled with the accent.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>VRX's switch colours (Skins/Vrx.xaml): accent, the text on it, the bar, its edge, hover.</summary>
    private const string SwitchAccent = "#76DCC6", SwitchOnAccent = "#0E1A2A", SwitchBar = "#0B1320", SwitchEdge = "#2A3B57", SwitchHover = "#22324C";

    /// <summary>Who may use the desktop.</summary>
    private enum ControlMode
    {
        /// <summary>The bots; the person watches.</summary>
        Off,

        /// <summary>The person; the bots may look but not touch.</summary>
        On,

        /// <summary>Both at once.</summary>
        Shared
    }

    private readonly ToggleButton _controlOff = new() { Content = Loc.Text("Off"), IsChecked = true };
    private readonly ToggleButton _controlOn = new() { Content = Loc.Text("On") };
    private readonly ToggleButton _controlShared = new() { Content = Loc.Text("Shared") };
    private Border? _controlSwitch;
    private ControlMode _controlMode;
    private string? _refusedChat;

    /// <summary>The person's mouse and keyboard reach the desktop: Control is On or Shared.</summary>
    private bool PersonCanUseDesktop => _phoneControl == null && _controlMode != ControlMode.Off;

    /// <summary>The bots' mouse and keyboard are refused: Control is On.</summary>
    private bool BotsMustNotTouch => _controlMode == ControlMode.On;

    /// <summary>The "Control Off | On | Shared" pill.</summary>
    private Control BuildControlSwitch()
    {
        if (_controlSwitch != null)
        {
            Trace.WriteLine("PersonaBotView.BuildControlSwitch: already built, reusing it");
            return _controlSwitch;
        }
        RestoreControl();
        Trace.WriteLine($"PersonaBotView.BuildControlSwitch enter: mode={_controlMode}");
        _controlSwitch = SwitchPill(Loc.Text("Control"), [
            (_controlOff, () => ChooseControl(ControlMode.Off)), (_controlOn, () => ChooseControl(ControlMode.On)), (_controlShared, () => ChooseControl(ControlMode.Shared))]);
        void ChooseControl(ControlMode mode)
        {
            Trace.WriteLine($"PersonaBotView.BuildControlSwitch: the person chose Control {mode} (was {_controlMode})");
            SetControl(mode);
        }
        ToolTip.SetTip(_controlSwitch, Loc.Text("Who uses the desktop. Off: the bots, while you watch. On: you, and the bots can look but not touch until you switch back, when the bot that was working carries on. " +
            "Shared: you and the bots at the same time."));
        Trace.WriteLine("PersonaBotView.BuildControlSwitch exit");
        return _controlSwitch;
    }

    /// <summary>
    /// A switch in VRX's style: a small caption over a pill of segments (toggles), the chosen one filled with the accent,
    /// the others transparent with a hover tint. Each segment runs its action when clicked.
    /// </summary>
    private static Border SwitchPill(string caption, IReadOnlyList<(ToggleButton Segment, Action Chosen)> segments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caption);
        ArgumentNullException.ThrowIfNull(segments);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (segment, chosen) in segments)
        {
            segment.MinWidth = 46; segment.Padding = new Thickness(14, 3); segment.FontSize = 12; segment.FontWeight = FontWeight.SemiBold;
            segment.CornerRadius = new CornerRadius(20); segment.HorizontalContentAlignment = HorizontalAlignment.Center;
            segment.Cursor = new Cursor(StandardCursorType.Hand);
            segment.Click += (_, _) => chosen();
            row.Children.Add(segment);
        }
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = caption, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Foreground = Brush("#C9D5E8") });
        stack.Children.Add(row);
        var pill = ToolbarPill(stack);
        var r = pill.Resources;
        IBrush B(string c) => Brush(c);
        r["ToggleButtonBackground"] = Brushes.Transparent; r["ToggleButtonBackgroundPointerOver"] = B(SwitchHover); r["ToggleButtonBackgroundPressed"] = B(SwitchHover);
        r["ToggleButtonBackgroundChecked"] = B(SwitchAccent); r["ToggleButtonBackgroundCheckedPointerOver"] = B(SwitchAccent); r["ToggleButtonBackgroundCheckedPressed"] = B(SwitchAccent);
        r["ToggleButtonForeground"] = B("#C9D5E8"); r["ToggleButtonForegroundPointerOver"] = B("#E8EEF8"); r["ToggleButtonForegroundPressed"] = B("#E8EEF8");
        r["ToggleButtonForegroundChecked"] = B(SwitchOnAccent); r["ToggleButtonForegroundCheckedPointerOver"] = B(SwitchOnAccent); r["ToggleButtonForegroundCheckedPressed"] = B(SwitchOnAccent);
        foreach (var key in new[] { "ToggleButtonBorderBrush", "ToggleButtonBorderBrushPointerOver", "ToggleButtonBorderBrushPressed", "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" })
            r[key] = Brushes.Transparent;
        return pill;
    }

    private readonly Dictionary<string, ToggleButton> _botSegments = new(StringComparer.Ordinal);
    private Border? _botSwitch;

    /// <summary>
    /// The "Bot control Helpful | Quiet | Off" pill: how the helper bot behaves. One setting for the
    /// whole app (Mascot.HelperBotMode), so every tab's switch shows the same and follows a change made anywhere.
    /// </summary>
    private Control BuildBotSwitch()
    {
        if (_botSwitch != null) return _botSwitch;
        Trace.WriteLine($"PersonaBotView.BuildBotSwitch enter: {Mascot.HelperBotMode.Current}");
        var segments = new List<(ToggleButton, Action)>();
        foreach (var mode in Mascot.HelperBotMode.All)
        {
            var segment = new ToggleButton { Content = Mascot.HelperBotMode.Label(mode) };
            _botSegments[mode] = segment;
            segments.Add((segment, () =>
            {
                Trace.WriteLine($"PersonaBotView.BuildBotSwitch: the person chose Bot control {mode} (was {Mascot.HelperBotMode.Current})");
                Mascot.HelperBotMode.Set(mode, _settings, save: !_preview);
                ShowBotMode(Mascot.HelperBotMode.Current);
            }));
        }
        _botSwitch = SwitchPill(Loc.Text("Bot control"), segments);
        ToolTip.SetTip(_botSwitch, Mascot.HelperBotMode.Explained);
        ShowBotMode(Mascot.HelperBotMode.Current);
        // Follow a change made elsewhere (another tab, Settings, Shift+F1) while on screen.
        void Follow(string mode) => Avalonia.Threading.Dispatcher.UIThread.Post(() => ShowBotMode(mode));
        _botSwitch.AttachedToVisualTree += (_, _) => { Mascot.HelperBotMode.Changed += Follow; ShowBotMode(Mascot.HelperBotMode.Current); };
        _botSwitch.DetachedFromVisualTree += (_, _) => Mascot.HelperBotMode.Changed -= Follow;
        Trace.WriteLine("PersonaBotView.BuildBotSwitch exit");
        return _botSwitch;
    }

    /// <summary>Exactly one segment of the Bot control switch checked: the one for <paramref name="mode"/>.</summary>
    private void ShowBotMode(string mode)
    {
        foreach (var (key, segment) in _botSegments) segment.IsChecked = key == mode;
    }

    /// <summary>
    /// The Control switch as it was left (Settings.Control), quietly: no status line and no bot told, as nothing is
    /// working yet when the switch is first built.
    /// </summary>
    private void RestoreControl()
    {
        if (!Enum.TryParse<ControlMode>(_settings.Control, ignoreCase: true, out var saved))
        {
            Trace.TraceWarning($"PersonaBotView.RestoreControl: \"{_settings.Control}\" isn't a Control mode; staying {_controlMode}");
            return;
        }
        _controlOff.IsChecked = saved == ControlMode.Off; _controlOn.IsChecked = saved == ControlMode.On; _controlShared.IsChecked = saved == ControlMode.Shared;
        if (saved == _controlMode) return;
        Trace.WriteLine($"PersonaBotView.RestoreControl: {_controlMode} -> {saved} (as it was left)");
        _controlMode = saved;
        if (_tools != null) _tools.PersonHasControl = BotsMustNotTouch;
        UpdateDesktopCursor();
        if (_vm != null) ShowControlState();
    }

    /// <summary>The label over the desktop, for a running machine whose Control is On or Shared (Off shows LIVE).</summary>
    private void ShowControlState()
    {
        if (_phoneControl != null) { _desktopState.Text = Loc.Text("PHONE HAS CONTROL"); _desktopState.Foreground = Brush(SwitchAccent); }
        else if (_controlMode == ControlMode.On) { _desktopState.Text = Loc.Text("YOU HAVE CONTROL"); _desktopState.Foreground = Brush(SwitchAccent); }
        else if (_controlMode == ControlMode.Shared) { _desktopState.Text = Loc.TextFor("desktop state", "SHARED"); _desktopState.Foreground = Brush(SwitchAccent); }
    }

    /// <summary>Sets who may use the desktop, and tells the bot that is working, or was stopped, what changed.</summary>
    /// <param name="announce">False when a bot took the desktop back itself: it needs no telling.</param>
    private void SetControl(ControlMode mode, bool announce = true)
    {
        if (announce) _phoneControl?.Cancel();
        // A toggle un-checks itself when clicked again: the switch always shows exactly one segment.
        _controlOff.IsChecked = mode == ControlMode.Off; _controlOn.IsChecked = mode == ControlMode.On; _controlShared.IsChecked = mode == ControlMode.Shared;
        if (mode == _controlMode) return;
        var before = _controlMode;
        _controlMode = mode;
        Trace.WriteLine($"PersonaBotView.SetControl: {before} -> {mode}; running={_run != null}, refused chat={_refusedChat ?? "none"}");
        // Kept for next time the app starts.
        if (!_preview && _settings.Control != mode.ToString())
        {
            _settings.Control = mode.ToString();
            try { _settings.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"PersonaBotView.SetControl: couldn't save Control {mode}: {ex.Message}"); }
        }
        if (_tools != null) _tools.PersonHasControl = BotsMustNotTouch;
        UpdateDesktopCursor();
        NoteControlChanged();
        if (mode == ControlMode.On)
        {
            _refusedChat = null;
            // A bot mid-task hears at its next step, rather than finding out by being refused.
            if (_run != null) _chat?.QueueInstruction(GuestTools.PersonHasControlMessage);
            TellBackground(GuestTools.PersonHasControlMessage);
            _desktopState.Text = Loc.Text("YOU HAVE CONTROL"); _desktopState.Foreground = Brush(SwitchAccent);
            UpdateDesktopHint();
            SetStatus(Loc.Text("You have the desktop: the bots can look but not touch until you give it back."));
            Trace.WriteLine($"PersonaBotView.SetControl exit: person has control, working bot told={_run != null && _chat != null}");
            return;
        }
        if (mode == ControlMode.Shared) { _desktopState.Text = Loc.TextFor("desktop state", "SHARED"); _desktopState.Foreground = Brush(SwitchAccent); }
        else
        {
            _desktopState.Text = _frozen ? Loc.Text("FROZEN") : _pauseReady ? Loc.Text("AI PAUSED · LIVE") : Loc.TextFor("desktop state", "LIVE");
            _desktopState.Foreground = Brush(_pauseReady || _frozen ? "#FBBF24" : "#34D399");
        }
        UpdateDesktopHint();
        if (!announce)
        {
            Trace.WriteLine($"PersonaBotView.SetControl exit: {mode} without telling the bots (a bot took it back)");
            _refusedChat = null;
            return;
        }
        if (before == ControlMode.On)
        {
            // The bots were stopped: the one working, or the one that was refused, carries on.
            var back = mode == ControlMode.Shared
                ? "You can use the desktop again, and I'm sharing it with you: I may click and type on it while you work. Carry on where you left off: look at the screen before each action, as I may have changed it."
                : "I've given you control of the desktop back. Carry on where you left off: look at the screen first, as I may have changed it.";
            Trace.WriteLine($"PersonaBotView.SetControl: given back ({mode}); {(_run != null ? "working bot told" : _refusedChat != null && _refusedChat == _chatStore?.ActiveId && _chat != null ? "refused chat " + _refusedChat + " restarting" : "no bot to tell")}");
            TellBackground(back);
            if (_run != null) _chat?.QueueInstruction(back);
            else if (_refusedChat != null && _refusedChat == _chatStore?.ActiveId && _chat != null) _ = StartRunAsync(back, null);
            else SetStatus(mode == ControlMode.Shared ? Loc.Text("You and the bots share the desktop.") : Loc.Text("You gave the desktop back."));
            _refusedChat = null;
            Trace.WriteLine("PersonaBotView.SetControl exit: given back");
            return;
        }
        // Between Off and Shared the bots never stopped: a working bot just hears who else is on the desktop.
        if (_run != null) _chat?.QueueInstruction(mode == ControlMode.Shared ? GuestTools.DesktopSharedMessage : GuestTools.DesktopYoursMessage);
        TellBackground(mode == ControlMode.Shared ? GuestTools.DesktopSharedMessage : GuestTools.DesktopYoursMessage);
        SetStatus(mode == ControlMode.Shared ? Loc.Text("You and the bots share the desktop: both can click and type.") : Loc.Text("The bots have the desktop."));
        Trace.WriteLine($"PersonaBotView.SetControl exit: {before} -> {mode}, working bot told={_run != null && _chat != null}");
    }

    private long _lastNudge;

    /// <summary>
    /// With control, over a machine that draws its own cursor, the PC's arrow hides there: Linux's cursor (in its real
    /// shape: resize arrows, the hand over links) is the one to follow. Otherwise the PC's arrow shows.
    /// </summary>
    private void UpdateDesktopCursor()
    {
        // A bot's own screen always draws its cursor into the picture. The holding screen has no cursor of its own.
        var own = PersonCanUseDesktop && !_holdingChatScreen && (_botScreen != null || _vm?.DrawsOwnCursor == true);
        // The blue AI pointer marks where the bots point, so it shows while they can use the desktop (Control off
        // or shared); with Control on the pointer is the person's alone and the marker would be a stranger there.
        _screen.ShowAiPointer = _phoneControl == null && !BotsMustNotTouch;
        // Drawing: a crayon shows where the ink goes.
        if (_screen.Annotating)
        {
            Trace.WriteLine("PersonaBotView.UpdateDesktopCursor: drawing; the pointer is a crayon");
            _screen.Cursor = DesktopSurface.PenCursor;
            return;
        }
        Trace.WriteLine($"PersonaBotView.UpdateDesktopCursor: control={_controlMode}, AI pointer={_screen.ShowAiPointer}, hide PC arrow={own}");
        _screen.Cursor = new Avalonia.Input.Cursor(own ? Avalonia.Input.StandardCursorType.None : Avalonia.Input.StandardCursorType.Arrow);
    }

    /// <summary>With Control off the desktop is the bots': a click or key there says how to take it (at most every few seconds).</summary>
    private void NudgeTakeControl()
    {
        var now = Environment.TickCount64;
        if (now - _lastNudge < 4000) return;
        _lastNudge = now;
        Trace.WriteLine("PersonaBotView.NudgeTakeControl: the person used the desktop with Control off");
        SetStatus(Loc.Text("The bots have the desktop: switch Control to On to use it yourself, or Shared to use it alongside them."));
    }

    /// <summary>A bot took the desktop back itself (cu_take_control): flip the switch and say who and why, without telling it to carry on.</summary>
    private void NoteControlTakenBack(string reason, string? chatId)
    {
        ArgumentNullException.ThrowIfNull(reason);
        Trace.WriteLine($"PersonaBotView.NoteControlTakenBack: chat {chatId ?? "?"}: {reason}");
        _refusedChat = null;
        SetControl(ControlMode.Off, announce: false);
        SetStatus(Loc.Format("{0} took back control: {1}", _persona.Name, reason));
        ShowSpeech("PersonaBot", Loc.Format("I've taken the desktop back: {0}", reason));
    }

    /// <summary>A bot's mouse or keyboard was refused while the person had control: remember which chat, to tell it on give back.</summary>
    private void NoteInputRefused(string? chatId)
    {
        Trace.WriteLine($"PersonaBotView.NoteInputRefused: chat {chatId ?? "?"}");
        _refusedChat = chatId ?? _chatStore?.ActiveId;
    }
}
