using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// Take control / give back, as Automaton does with its VPS: "Control On" gives the person the desktop and the
/// bots may look but not touch (GuestTools refuses their mouse and keyboard, and the running bot is told to end
/// its turn); "Off" gives it back, and the chat a bot was working in is told to carry on. Styled like VRX's
/// "Controllers Off | On" switch: a small caption over a pill of two segments, the chosen one filled with the accent.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>VRX's switch colours (Skins/Vrx.xaml): accent, the text on it, the bar, its edge, hover.</summary>
    private const string SwitchAccent = "#76DCC6", SwitchOnAccent = "#0E1A2A", SwitchBar = "#0B1320", SwitchEdge = "#2A3B57", SwitchHover = "#22324C";

    private readonly ToggleButton _controlOff = new() { Content = "Off", IsChecked = true };
    private readonly ToggleButton _controlOn = new() { Content = "On" };
    private Border? _controlSwitch;
    private bool _personHasControl;
    private string? _refusedChat;

    /// <summary>The "Control Off | On" pill.</summary>
    private Control BuildControlSwitch()
    {
        if (_controlSwitch != null) return _controlSwitch;
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (segment, on) in new[] { (_controlOff, false), (_controlOn, true) })
        {
            segment.MinWidth = 46; segment.Padding = new Thickness(14, 3); segment.FontSize = 12; segment.FontWeight = FontWeight.SemiBold;
            segment.CornerRadius = new CornerRadius(20); segment.HorizontalContentAlignment = HorizontalAlignment.Center;
            segment.Cursor = new Cursor(StandardCursorType.Hand);
            segment.Click += (_, _) => SetPersonControl(on);
            segments.Children.Add(segment);
        }
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "Control", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Foreground = Brush("#C9D5E8") });
        stack.Children.Add(segments);
        _controlSwitch = new Border
        {
            Child = stack, Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center
        };
        // The segments are toggles styled as VRX's: transparent, hover tint, the chosen one filled with the accent.
        var r = _controlSwitch.Resources;
        IBrush B(string c) => Brush(c);
        r["ToggleButtonBackground"] = Brushes.Transparent; r["ToggleButtonBackgroundPointerOver"] = B(SwitchHover); r["ToggleButtonBackgroundPressed"] = B(SwitchHover);
        r["ToggleButtonBackgroundChecked"] = B(SwitchAccent); r["ToggleButtonBackgroundCheckedPointerOver"] = B(SwitchAccent); r["ToggleButtonBackgroundCheckedPressed"] = B(SwitchAccent);
        r["ToggleButtonForeground"] = B("#C9D5E8"); r["ToggleButtonForegroundPointerOver"] = B("#E8EEF8"); r["ToggleButtonForegroundPressed"] = B("#E8EEF8");
        r["ToggleButtonForegroundChecked"] = B(SwitchOnAccent); r["ToggleButtonForegroundCheckedPointerOver"] = B(SwitchOnAccent); r["ToggleButtonForegroundCheckedPressed"] = B(SwitchOnAccent);
        foreach (var key in new[] { "ToggleButtonBorderBrush", "ToggleButtonBorderBrushPointerOver", "ToggleButtonBorderBrushPressed", "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" })
            r[key] = Brushes.Transparent;
        ToolTip.SetTip(_controlSwitch, "Take control of the desktop (On): the bots can look but not touch until you give it back (Off), and the bot that was working carries on.");
        return _controlSwitch;
    }

    /// <summary>Takes control of the desktop, or gives it back.</summary>
    /// <param name="announce">Giving it back tells the waiting bot to carry on; false when a bot took it back itself.</param>
    private void SetPersonControl(bool take, bool announce = true)
    {
        // A toggle un-checks itself when clicked again: the switch always shows exactly one side.
        _controlOn.IsChecked = take; _controlOff.IsChecked = !take;
        if (take == _personHasControl) return;
        _personHasControl = take;
        Trace.WriteLine($"PersonaBotView.SetPersonControl: the person {(take ? "takes" : "gives back")} control; running={_run != null}, refused chat={_refusedChat ?? "none"}");
        if (_tools != null) _tools.PersonHasControl = take;
        UpdateDesktopCursor();
        if (take)
        {
            _refusedChat = null;
            // A bot mid-task hears at its next step, rather than finding out by being refused.
            if (_run != null) _chat?.QueueInstruction(GuestTools.PersonHasControlMessage);
            _desktopState.Text = "YOU HAVE CONTROL"; _desktopState.Foreground = Brush(SwitchAccent);
            UpdateDesktopHint();
            SetStatus("You have the desktop: the bots can look but not touch until you give it back.");
            return;
        }
        _desktopState.Text = _frozen ? "FROZEN" : _pauseReady ? "AI PAUSED · LIVE" : "LIVE";
        _desktopState.Foreground = Brush(_pauseReady || _frozen ? "#FBBF24" : "#34D399");
        UpdateDesktopHint();
        if (!announce) { _refusedChat = null; return; }
        const string back = "I've given you control of the desktop back. Carry on where you left off: look at the screen first, as I may have changed it.";
        if (_run != null) _chat?.QueueInstruction(back);
        else if (_refusedChat != null && _refusedChat == _chatStore?.ActiveId && _chat != null) _ = StartRunAsync(back, null);
        else SetStatus("You gave the desktop back.");
        _refusedChat = null;
    }

    private long _lastNudge;

    /// <summary>
    /// With control, over a machine that draws its own cursor, the PC's arrow hides there: Linux's cursor (in its real
    /// shape: resize arrows, the hand over links) is the one to follow. Otherwise the PC's arrow shows.
    /// </summary>
    private void UpdateDesktopCursor()
    {
        // A bot's own screen always draws its cursor into the picture.
        var own = _personHasControl && (_botScreen != null || _vm?.DrawsOwnCursor == true);
        // The blue AI pointer marks where the bots point, so it shows only while they have the desktop (Control off);
        // with Control on the pointer is the person's and the marker would be a stranger on their screen.
        _screen.ShowAiPointer = !_personHasControl && _botScreen == null;
        Trace.WriteLine($"PersonaBotView.UpdateDesktopCursor: person has control={_personHasControl}, AI pointer={_screen.ShowAiPointer}, hide PC arrow={own}");
        _screen.Cursor = new Avalonia.Input.Cursor(own ? Avalonia.Input.StandardCursorType.None : Avalonia.Input.StandardCursorType.Arrow);
    }

    /// <summary>With Control off the desktop is the bots': a click or key there says how to take it (at most every few seconds).</summary>
    private void NudgeTakeControl()
    {
        var now = Environment.TickCount64;
        if (now - _lastNudge < 4000) return;
        _lastNudge = now;
        Trace.WriteLine("PersonaBotView.NudgeTakeControl: the person used the desktop with Control off");
        SetStatus("The bots have the desktop: switch Control on to use it yourself.");
    }

    /// <summary>A bot took the desktop back itself (cu_take_control): flip the switch and say who and why, without telling it to carry on.</summary>
    private void NoteControlTakenBack(string reason, string? chatId)
    {
        ArgumentNullException.ThrowIfNull(reason);
        Trace.WriteLine($"PersonaBotView.NoteControlTakenBack: chat {chatId ?? "?"}: {reason}");
        _refusedChat = null;
        SetPersonControl(false, announce: false);
        SetStatus($"{_persona.Name} took back control: {reason}");
        ShowSpeech("PersonaBot", "I've taken the desktop back: " + reason);
    }

    /// <summary>A bot's mouse or keyboard was refused while the person had control: remember which chat, to tell it on give back.</summary>
    private void NoteInputRefused(string? chatId)
    {
        Trace.WriteLine($"PersonaBotView.NoteInputRefused: chat {chatId ?? "?"}");
        _refusedChat = chatId ?? _chatStore?.ActiveId;
    }
}
