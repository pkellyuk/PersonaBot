using System;
using System.Threading;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using System.Linq;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The VPS - the model's own computer - live on the phone (XADVPS.md §3): its screen as the Director's
/// host sends it, what it is doing and who has it, Start / Stop / Reset, and Take control / Give back.
/// With control, the screen is a touchpad (VpsTouchpadView) and a keyboard button brings up
/// Android's keyboard plus a strip of the keys it lacks. Pictures are asked for only while this
/// screen is showing; leaving it, or the phone locking, stops them.
/// </summary>
[Activity(
    Label = "VPS",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    Exported = false,
    // Turning the phone keeps the screen (and its picture) rather than rebuilding it.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
public class ComputerActivity : Activity
{
    private const int PaddingDip = 12;
    private static readonly TimeSpan ResetConfirmWindow = TimeSpan.FromSeconds(5);

    private DirectorVpsClient? _vps;
    private VpsTouchpadView? _screen;
    private Button? _takeButton;
    private Button? _giveBackButton;
    private Button? _keyboardButton;
    private LinearLayout? _keyStrip;
    private EditText? _keySink;
    private readonly System.Collections.Generic.Dictionary<string, Button> _latches = new();
    private readonly System.Collections.Generic.HashSet<string> _latched = new();
    private bool _youHaveControl;
    private TextView? _placeholder;
    private TextView? _status;
    private TextView? _footer;
    private Button? _startButton;
    private Button? _stopButton;
    private Button? _resetButton;

    // The speaker button (XVPSAUDIO): off until tapped each time the screen opens.
    private Button? _soundButton;
    private VpsSoundPlayer? _sound;
    private int _decoding;
    private long _frames;
    private long _bytes;
    private DateTime _resetArmedUntil = DateTime.MinValue;
    private bool _resumed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ComputerActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);
        SetContentView(BuildLayout());
        _pages = new PageNavigator(
            this,
            DirectorPage.Vps,
            blocksSwipeAt: e => (_screen?.InControl == true || _screen?.IsZoomed == true) && PageNavigator.IsInside(_screen, e));
        AutomatonDebug.LogInfo("ComputerActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ComputerActivity.OnResume: Entry");
        base.OnResume();
        _pages?.Reset();
        _resumed = true;

        // The connection may have been rebuilt (settings changed) while we were away.
        _vps = DirectorApp.Vps(this);
        _vps.StateReceived += OnState;
        _vps.FrameReceived += OnFrame;
        _vps.AudioReceived += OnAudio;
        RenderSound();
        if (_vps.State != null)
        {
            Render(_vps.State);
        }

        var metrics = Resources?.DisplayMetrics;
        var longest = metrics == null ? VpsWidth : Math.Max(metrics.WidthPixels, metrics.HeightPixels);
        _ = _vps.StartWatchingAsync(Math.Min(VpsWidth, longest));
        AutomatonDebug.LogInfo($"ComputerActivity.OnResume: Exit - watching, pictures up to {Math.Min(VpsWidth, longest)} wide");
    }

    protected override void OnPause()
    {
        AutomatonDebug.LogInfo("ComputerActivity.OnPause: Entry");
        _pages?.Snapshot();
        _resumed = false;
        if (_vps != null)
        {
            _vps.StateReceived -= OnState;
            _vps.FrameReceived -= OnFrame;
            _vps.AudioReceived -= OnAudio;
            _ = _vps.StopWatchingAsync();
        }

        // Stopping watching turns the sound off too; the player goes with it.
        StopSoundPlayer();

        base.OnPause();
        AutomatonDebug.LogInfo($"ComputerActivity.OnPause: Exit - {_frames} picture(s), {_bytes / 1024} KB this time");
    }

    /// <summary>The speaker button: the VPS's sound with the pictures, or not.</summary>
    private void ToggleSound()
    {
        if (_vps == null)
        {
            return;
        }

        var on = !_vps.Sound;
        AutomatonDebug.LogInfo($"ComputerActivity.ToggleSound: {(on ? "on" : "off")}");
        if (on)
        {
            _sound ??= new VpsSoundPlayer(24000, 1);
        }
        else
        {
            StopSoundPlayer();
        }

        _ = _vps.SetSoundAsync(on);
        RenderSound();
    }

    private void RenderSound()
    {
        if (_soundButton == null)
        {
            return;
        }

        var on = _vps?.Sound == true;
        var accent = on ? NeonTheme.Lime : NeonTheme.Dim;
        _soundButton.Text = on ? "Sound ●" : "Sound";
        _soundButton.Background = NeonTheme.PillButton(this, accent);
        _soundButton.SetTextColor(accent);
    }

    /// <summary>A tenth of a second of the VPS's sound, from the socket's thread: straight to the player's queue.</summary>
    private void OnAudio(DirectorVpsAudioBody header, byte[] pcm)
    {
        var player = _sound;
        if (player == null)
        {
            return;
        }

        player.Add(pcm);
    }

    private void StopSoundPlayer()
    {
        var player = _sound;
        _sound = null;
        player?.Dispose();
    }

    protected override void OnDestroy()
    {
        _screen?.ClearPicture();
        base.OnDestroy();
    }

    // Swiping between the screens. The picture is a touchpad while the phone has control (or is
    // zoomed in, when one finger pans), so swipes start anywhere else then; while only watching,
    // a swipe anywhere leaves.
    private PageNavigator? _pages;

    /// <summary>Back: one screen towards the Director.</summary>
    public override void OnBackPressed()
    {
        if (_pages?.Back() != true)
        {
            base.OnBackPressed();
        }
    }

    public override bool DispatchTouchEvent(MotionEvent? e) =>
        _pages != null ? _pages.Dispatch(e, ev => base.DispatchTouchEvent(ev)) : base.DispatchTouchEvent(e);


    /// <summary>The VPS's width; pictures wider than the phone shows are not worth sending.</summary>
    private const int VpsWidth = 1280;

    private View BuildLayout()
    {
        var padding = NeonTheme.Dip(this, PaddingDip);
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        root.AddView(PageNavigator.Indicator(this, DirectorPage.Vps));

        // What the VPS is doing, across the whole width; the buttons on a row of their own below,
        // sliding sideways when there are more than fit (beside them, the words were squeezed into
        // a column a few letters wide).
        var titles = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        };
        titles.AddView(NeonTheme.Heading(this, "VPS", NeonTheme.Magenta, 18f));
        _status = NeonTheme.Label(this, "Asking for the VPS…");
        titles.AddView(_status);
        root.AddView(titles);

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);

        _takeButton = NeonTheme.StylePill(this, new Button(this) { Text = "Take control" }, NeonTheme.Cyan, 12f);
        _takeButton.Click += (_, _) => Control(DirectorVpsActions.Take);
        _takeButton.Visibility = ViewStates.Gone;
        header.AddView(_takeButton);

        _giveBackButton = NeonTheme.StylePill(this, new Button(this) { Text = "Give back" }, NeonTheme.Violet, 12f);
        _giveBackButton.Click += (_, _) => Control(DirectorVpsActions.GiveBack);
        _giveBackButton.Visibility = ViewStates.Gone;
        header.AddView(_giveBackButton);

        _startButton = NeonTheme.StylePill(this, new Button(this) { Text = "Start" }, NeonTheme.Lime, 12f);
        _startButton.Click += (_, _) => Control(DirectorVpsActions.Start);
        _startButton.Visibility = ViewStates.Gone;
        header.AddView(_startButton);

        _stopButton = NeonTheme.StylePill(this, new Button(this) { Text = "Stop" }, NeonTheme.Amber, 12f);
        _stopButton.Click += (_, _) => Control(DirectorVpsActions.Stop);
        header.AddView(_stopButton);

        _resetButton = NeonTheme.StylePill(this, new Button(this) { Text = "Reset" }, NeonTheme.Alarm, 12f);
        _resetButton.Click += (_, _) => OnResetClicked();
        header.AddView(_resetButton);

        _soundButton = NeonTheme.StylePill(this, new Button(this) { Text = "Sound" }, NeonTheme.Lime, 12f);
        _soundButton.Click += (_, _) => ToggleSound();
        _soundButton.Visibility = ViewStates.Gone;
        header.AddView(_soundButton);
        var buttons = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        buttons.SetPadding(0, padding / 3, 0, 0);
        buttons.AddView(header);
        root.AddView(buttons);

        // The picture, fitted; the placeholder says why there is none.
        var frame = new FrameLayout(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        };
        frame.SetPadding(0, padding / 2, 0, padding / 2);
        _screen = new VpsTouchpadView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };
        _screen.PointerSent += (x, y, buttons) => SendInput(new DirectorVpsInputBody { Kind = DirectorVpsInputKinds.Pointer, X = x, Y = y, Buttons = buttons });
        _screen.WheelSent += (x, y, notches) => SendInput(new DirectorVpsInputBody { Kind = DirectorVpsInputKinds.Wheel, X = x, Y = y, Notches = notches });
        frame.AddView(_screen);

        // Catches Android's keyboard while it is up; never seen. Holds one zero-width character so
        // a Backspace on an "empty" box still shows up as a change on keyboards that send no key events.
        _keySink = new EditText(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(1, 1),
            Alpha = 0f,
            ImeOptions = (ImeAction)((int)ImeAction.None | (int)ImeFlags.NoExtractUi),
            InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword
        };
        _keySink.Text = KeySinkSentinel;
        _keySink.AfterTextChanged += OnKeySinkChanged;
        _keySink.KeyPress += OnKeySinkKey;
        frame.AddView(_keySink);

        _placeholder = NeonTheme.Label(this, "Waiting for the VPS's screen…");
        _placeholder.Gravity = GravityFlags.Center;
        _placeholder.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        frame.AddView(_placeholder);
        root.AddView(frame);

        root.AddView(BuildKeyStrip(padding));

        _footer = NeonTheme.Label(this, string.Empty);
        _footer.TextSize = 11f;
        root.AddView(_footer);
        return root;
    }

    private void OnState(DirectorVpsStateBody state) => RunOnUiThread(() => Render(state));

    private void Render(DirectorVpsStateBody state)
    {
        if (_status == null || _startButton == null || _stopButton == null || _resetButton == null || _placeholder == null)
        {
            return;
        }

        string text;
        if (!state.Available)
        {
            text = "This Automaton has no VPS (or it is switched off in its settings).";
        }
        else
        {
            text = state.Running ? "running" : string.IsNullOrEmpty(state.State) ? "unknown" : Describe(state.State);
            if (state.ModelHasScreen)
            {
                text += " · the model has the screen";
            }

            text += state.Controller switch
            {
                DirectorVpsController.Desktop => " · Operator has control at the desk",
                DirectorVpsController.Client => state.YouHaveControl ? " · you have control" : $" · {state.ControllerName} has control",
                _ => string.Empty
            };

            if (state.Busy.Length > 0)
            {
                text += $" · {state.Busy}";
            }
        }

        _status.Text = text;
        var idle = state.Available && state.Busy.Length == 0;
        _youHaveControl = state.YouHaveControl && state.Running;
        if (_screen != null)
        {
            _screen.InControl = _youHaveControl;
        }

        if (_takeButton != null && _giveBackButton != null && _keyStrip != null)
        {
            _takeButton.Visibility = state.Running && !state.YouHaveControl ? ViewStates.Visible : ViewStates.Gone;
            _takeButton.Enabled = idle;
            _giveBackButton.Visibility = state.YouHaveControl ? ViewStates.Visible : ViewStates.Gone;
            _giveBackButton.Enabled = idle;
            _keyStrip.Visibility = _youHaveControl ? ViewStates.Visible : ViewStates.Gone;
            if (!_youHaveControl)
            {
                HideKeyboard();
                ClearLatches();
            }
        }
        _startButton.Visibility = state.Available && !state.Running ? ViewStates.Visible : ViewStates.Gone;
        _startButton.Enabled = idle;
        _stopButton.Visibility = state.Running ? ViewStates.Visible : ViewStates.Gone;
        _stopButton.Enabled = idle;
        _resetButton.Visibility = state.Running ? ViewStates.Visible : ViewStates.Gone;
        _resetButton.Enabled = idle;
        if (_soundButton != null)
        {
            _soundButton.Visibility = state.Running ? ViewStates.Visible : ViewStates.Gone;
        }

        if (!state.Running)
        {
            _placeholder.Text = !state.Available ? "No VPS here." : state.Busy.Length > 0 ? state.Busy : "The VPS is off. Start it to see its screen.";
            _placeholder.Visibility = ViewStates.Visible;
        }

        if (state.Error.Length > 0)
        {
            Toast.MakeText(this, state.Error, ToastLength.Long)?.Show();
        }
    }

    private static string Describe(string state) => state.ToLowerInvariant() switch
    {
        "poweroff" or "aborted" => "off",
        "saved" => "off (state saved)",
        "restoring" or "restoringsnapshot" => "being reset",
        "starting" => "starting",
        "stopping" => "shutting down",
        "paused" => "paused",
        _ => state
    };

    private void OnFrame(DirectorVpsFrameBody frame, byte[] jpeg)
    {
        // Decoded here, off the UI thread; a picture arriving mid-decode is skipped, not queued.
        if (!_resumed || Interlocked.Exchange(ref _decoding, 1) == 1)
        {
            return;
        }

        Bitmap? bitmap;
        try
        {
            bitmap = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ComputerActivity.OnFrame: picture {frame.Seq} would not decode: {ex.Message}");
            Interlocked.Exchange(ref _decoding, 0);
            return;
        }

        if (bitmap == null)
        {
            Interlocked.Exchange(ref _decoding, 0);
            return;
        }

        RunOnUiThread(() =>
        {
            try
            {
                if (!_resumed || _screen == null)
                {
                    bitmap.Recycle();
                    return;
                }

                _screen.SetPicture(bitmap, frame.ScreenWidth, frame.ScreenHeight);
                if (_placeholder != null)
                {
                    _placeholder.Visibility = ViewStates.Gone;
                }

                _frames++;
                _bytes += jpeg.Length;
                if (_footer != null)
                {
                    _footer.Text = $"picture {frame.Seq} · {frame.Width}×{frame.Height} · {jpeg.Length / 1024} KB · {_bytes / 1024} KB this time";
                }
            }
            finally
            {
                Interlocked.Exchange(ref _decoding, 0);
            }
        });
    }

    private void OnResetClicked()
    {
        if (DateTime.UtcNow > _resetArmedUntil)
        {
            _resetArmedUntil = DateTime.UtcNow + ResetConfirmWindow;
            if (_resetButton != null)
            {
                _resetButton.Text = "Tap again";
            }

            _resetButton?.PostDelayed(() =>
            {
                if (DateTime.UtcNow >= _resetArmedUntil && _resetButton != null)
                {
                    _resetButton.Text = "Reset";
                }
            }, (long)ResetConfirmWindow.TotalMilliseconds);
            return;
        }

        _resetArmedUntil = DateTime.MinValue;
        if (_resetButton != null)
        {
            _resetButton.Text = "Reset";
        }

        Control(DirectorVpsActions.Reset);
    }

    // ---- Keyboard ----

    /// <summary>A zero-width space left in the hidden box, so deleting it reads as Backspace.</summary>
    private const string KeySinkSentinel = "\u200B";

    private View BuildKeyStrip(int padding)
    {
        var scroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        _keyStrip = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _keyStrip.SetPadding(0, padding / 4, 0, padding / 4);

        _keyboardButton = KeyButton("Keyboard", NeonTheme.Cyan, ToggleKeyboard);
        foreach (var latch in new[] { "ctrl", "alt", "win" })
        {
            var name = latch;
            _latches[name] = KeyButton(LatchLabel(name), NeonTheme.Violet, () => ToggleLatch(name));
        }

        foreach (var (label, keys) in new[]
                 {
                     ("Esc", "esc"), ("Tab", "tab"), ("←", "left"), ("↑", "up"), ("↓", "down"), ("→", "right"),
                     ("Enter", "enter"), ("Bksp", "backspace"), ("Del", "delete"), ("Home", "home"), ("End", "end")
                 })
        {
            var combination = keys;
            KeyButton(label, NeonTheme.Dim, () => SendKeys(combination));
        }

        scroll.AddView(_keyStrip);
        _keyStrip.Visibility = ViewStates.Gone;
        return scroll;
    }

    private static string LatchLabel(string name) => name == "win" ? "Win" : char.ToUpperInvariant(name[0]) + name[1..];

    private Button KeyButton(string label, Color accent, Action onClick)
    {
        var button = NeonTheme.StylePill(this, new Button(this) { Text = label }, accent, 12f);
        button.SetMinWidth(0);
        button.SetMinimumWidth(NeonTheme.Dip(this, 44));
        button.Click += (_, _) => onClick();
        _keyStrip!.AddView(button);
        return button;
    }

    private void ToggleKeyboard()
    {
        if (_keySink == null)
        {
            return;
        }

        var keyboard = (InputMethodManager?)GetSystemService(InputMethodService);
        if (_keyboardShown)
        {
            AutomatonDebug.LogInfo("ComputerActivity.ToggleKeyboard: hiding");
            HideKeyboard();
            return;
        }

        AutomatonDebug.LogInfo("ComputerActivity.ToggleKeyboard: showing");
        _keySink.RequestFocus();
        _keyboardShown = keyboard?.ShowSoftInput(_keySink, ShowFlags.Implicit) ?? false;
    }

    private bool _keyboardShown;

    private void HideKeyboard()
    {
        if (_keySink?.WindowToken == null)
        {
            return;
        }

        var keyboard = (InputMethodManager?)GetSystemService(InputMethodService);
        keyboard?.HideSoftInputFromWindow(_keySink.WindowToken, HideSoftInputFlags.None);
        _keyboardShown = false;
    }

    /// <summary>Ctrl, Alt and Win stay down for the next key - from the strip or the keyboard - then let go.</summary>
    private void ToggleLatch(string name)
    {
        if (!_latched.Remove(name))
        {
            _latched.Add(name);
        }

        if (_latches.TryGetValue(name, out var button))
        {
            button.Text = (_latched.Contains(name) ? "● " : string.Empty) + LatchLabel(name);
        }
    }

    private void ClearLatches()
    {
        foreach (var name in _latched.ToList())
        {
            ToggleLatch(name);
        }
    }

    /// <summary>A key or combination, with any latched modifiers in front.</summary>
    private void SendKeys(string keys)
    {
        var combination = _latched.Count == 0 ? keys : string.Join("+", new[] { "ctrl", "alt", "win" }.Where(_latched.Contains)) + "+" + keys;
        ClearLatches();
        SendInput(new DirectorVpsInputBody { Kind = DirectorVpsInputKinds.Keys, Keys = combination });
    }

    private bool _resettingSink;

    private void OnKeySinkChanged(object? sender, AfterTextChangedEventArgs e)
    {
        if (_resettingSink || _keySink == null)
        {
            return;
        }

        var text = _keySink.Text ?? string.Empty;
        if (!text.Contains(KeySinkSentinel))
        {
            // The sentinel was deleted: a Backspace from a keyboard that sends no key event.
            SendKeys("backspace");
        }

        foreach (var character in text.Replace(KeySinkSentinel, string.Empty))
        {
            if (character == '\n')
            {
                SendKeys("enter");
            }
            else if (_latched.Count > 0)
            {
                SendKeys(char.ToLowerInvariant(character).ToString());
            }
            else if (!char.IsControl(character))
            {
                SendInput(new DirectorVpsInputBody { Kind = DirectorVpsInputKinds.Text, Text = character.ToString() });
            }
        }

        _resettingSink = true;
        _keySink.Text = KeySinkSentinel;
        _keySink.SetSelection(KeySinkSentinel.Length);
        _resettingSink = false;
    }

    /// <summary>Keyboards that do send key events: Backspace, Enter, Delete, Tab and Escape as keys.</summary>
    private void OnKeySinkKey(object? sender, View.KeyEventArgs e)
    {
        e.Handled = false;
        if (e.Event?.Action != KeyEventActions.Down)
        {
            return;
        }

        var keys = e.KeyCode switch
        {
            Keycode.Del => "backspace",
            Keycode.ForwardDel => "delete",
            Keycode.Enter => "enter",
            Keycode.Tab => "tab",
            Keycode.Escape => "esc",
            _ => null
        };

        if (keys != null)
        {
            SendKeys(keys);
            e.Handled = true;
        }
    }

    private void SendInput(DirectorVpsInputBody input)
    {
        if (_vps == null || !_youHaveControl)
        {
            return;
        }

        _ = _vps.SendInputAsync(input);
    }

    private void Control(string action)
    {
        AutomatonDebug.LogInfo($"ComputerActivity.Control: {action}");
        if (_vps == null)
        {
            return;
        }

        _ = _vps.ControlAsync(action);
    }
}
