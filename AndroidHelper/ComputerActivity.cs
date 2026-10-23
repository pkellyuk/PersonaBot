using System;
using System.Threading;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The VPS - the model's own computer - live on the phone (XADVPS.md §3): its screen as the Director's
/// host sends it, what it is doing and who has it, and Start / Stop / Reset. Pictures are asked for
/// only while this screen is showing; leaving it, or the phone locking, stops them.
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
    private ImageView? _screen;
    private TextView? _placeholder;
    private TextView? _status;
    private TextView? _footer;
    private Button? _startButton;
    private Button? _stopButton;
    private Button? _resetButton;
    private Bitmap? _shown;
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
        AutomatonDebug.LogInfo("ComputerActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ComputerActivity.OnResume: Entry");
        base.OnResume();
        _resumed = true;

        // The connection may have been rebuilt (settings changed) while we were away.
        _vps = DirectorApp.Vps(this);
        _vps.StateReceived += OnState;
        _vps.FrameReceived += OnFrame;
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
        _resumed = false;
        if (_vps != null)
        {
            _vps.StateReceived -= OnState;
            _vps.FrameReceived -= OnFrame;
            _ = _vps.StopWatchingAsync();
        }

        base.OnPause();
        AutomatonDebug.LogInfo($"ComputerActivity.OnPause: Exit - {_frames} picture(s), {_bytes / 1024} KB this time");
    }

    protected override void OnDestroy()
    {
        _screen?.SetImageBitmap(null);
        _shown?.Recycle();
        _shown = null;
        base.OnDestroy();
    }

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

        // Header: what the VPS is doing, and the buttons.
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        var titles = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        titles.AddView(NeonTheme.Heading(this, "VPS", NeonTheme.Magenta, 18f));
        _status = NeonTheme.Label(this, "Asking for the VPS…");
        titles.AddView(_status);
        header.AddView(titles);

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
        root.AddView(header);

        // The picture, fitted; the placeholder says why there is none.
        var frame = new FrameLayout(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        };
        frame.SetPadding(0, padding / 2, 0, padding / 2);
        _screen = new ImageView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };
        _screen.SetScaleType(ImageView.ScaleType.FitCenter);
        _screen.SetBackgroundColor(Color.Black);
        frame.AddView(_screen);

        _placeholder = NeonTheme.Label(this, "Waiting for the VPS's screen…");
        _placeholder.Gravity = GravityFlags.Center;
        _placeholder.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        frame.AddView(_placeholder);
        root.AddView(frame);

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
        _startButton.Visibility = state.Available && !state.Running ? ViewStates.Visible : ViewStates.Gone;
        _startButton.Enabled = idle;
        _stopButton.Visibility = state.Running ? ViewStates.Visible : ViewStates.Gone;
        _stopButton.Enabled = idle;
        _resetButton.Visibility = state.Running ? ViewStates.Visible : ViewStates.Gone;
        _resetButton.Enabled = idle;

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

                var old = _shown;
                _screen.SetImageBitmap(bitmap);
                _shown = bitmap;
                old?.Recycle();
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
