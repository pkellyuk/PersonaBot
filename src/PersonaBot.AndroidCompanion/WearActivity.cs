using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Speech;
using Android.Text;
using Android.Views;
using Android.Widget;
using ColorStateList = Android.Content.Res.ColorStateList;
using OperationCanceledException = System.OperationCanceledException;

namespace PersonaBot;

[Activity(Label = "PersonaBot", Theme = "@style/PersonaBotTheme", Exported = false)]
public sealed partial class WearActivity : Activity
{
    private const int MicrophoneRequest = 41, DictationRequest = 42;
    private static readonly Color Background = Color.Rgb(12, 18, 31);
    private static readonly Color Ink = Color.Rgb(236, 242, 252);
    private static readonly Color Muted = Color.Rgb(171, 189, 211);
    private static readonly Color Accent = Color.Rgb(125, 226, 207);

    private WearLink _link = null!;
    private PhoneSpeech _speech = null!;
    private MascotAvatar _robot = null!;
    private MascotSpeechBubble _bubble = null!;
    private TextView _destination = null!;
    private Button _live = null!, _screen = null!, _voices = null!;
    private FrameLayout _root = null!;
    private View _home = null!, _shotPage = null!;
    private ImageView _image = null!;
    private Bitmap? _shot;
    private CancellationTokenSource? _work;
    private TaskCompletionSource<string>? _systemDictation;
    private bool? _afterPermission;
    private string? _lastReply;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Loc.SetSystemLanguage(Resources?.Configuration?.Locales.Get(0)?.ToLanguageTag());
        Loc.Configure(null);
        _link = new(this);
        _speech = new(this);
        using (var preferences = GetSharedPreferences(VoicePreferences, FileCreationMode.Private)!)
            _replyVoice = preferences.GetString(ReplyVoiceKey, null);
        Window?.AddFlags(WindowManagerFlags.Fullscreen);
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Background);

        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetGravity(GravityFlags.CenterHorizontal);
        column.SetPadding(Dp(22), Dp(15), Dp(22), Dp(18));
        _destination = new TextView(this)
        {
            Text = "PersonaBot", TextSize = 11, Gravity = GravityFlags.Center,
            Ellipsize = TextUtils.TruncateAt.End
        };
        _destination.SetSingleLine(true);
        _destination.SetTextColor(Muted);
        _destination.TooltipText = $"PersonaBot build {Automaton.Core.BuildInfo.Id}";
        column.AddView(_destination, new LinearLayout.LayoutParams(-1, -2));

        var stage = new FrameLayout(this);
        _robot = new MascotAvatar(this) { ContentDescription = "Talk to PersonaBot", Helpful = true };
        _robot.Click += (_, _) => StartVoice(live: false);
        var avatarSize = Dp(Math.Clamp((Resources?.Configuration?.ScreenWidthDp ?? 200) / 2, 72, 116));
        stage.AddView(_robot, new FrameLayout.LayoutParams(avatarSize, avatarSize, GravityFlags.Center));
        stage.LayoutChange += (_, _) =>
        {
            var size = Math.Min(avatarSize, stage.Height);
            if (size > 0 && _robot.LayoutParameters?.Height != size)
                _robot.LayoutParameters = new FrameLayout.LayoutParams(size, size, GravityFlags.Center);
        };
        column.AddView(stage, new LinearLayout.LayoutParams(-1, 0, 1));

        _bubble = new MascotSpeechBubble(this, Color.Rgb(31, 45, 67), Dp(7))
        {
            TextSize = 12, Gravity = GravityFlags.Center, Ellipsize = TextUtils.TruncateAt.End,
            AccessibilityLiveRegion = AccessibilityLiveRegion.Polite
        };
        _bubble.SetTextColor(Ink);
        _bubble.SetMaxLines(3);
        _bubble.SetPadding(Dp(9), Dp(9), Dp(9), Dp(5));
        _bubble.LayoutChange += (_, _) => _bubble.PointAt(_bubble.Width / 2f, above: false);
        _bubble.Click += (_, _) =>
        {
            if (_lastReply is not { } reply) return;
            using var dialog = new AlertDialog.Builder(this);
            dialog.SetMessage(reply);
            dialog.SetPositiveButton("Close", (_, _) => { });
            dialog.Show();
        };
        column.AddView(_bubble, new LinearLayout.LayoutParams(-1, -2));

        var controls = new LinearLayout(this);
        controls.SetGravity(GravityFlags.Center);
        _live = Control("Live", "Start live voice");
        _screen = Control("Screen", "Take a VM screenshot");
        _voices = Control("Voices", "Choose a reply voice");
        _live.Click += (_, _) =>
        {
            if (_work != null) { _work.Cancel(); return; }
            StartVoice(live: true);
        };
        _screen.Click += (_, _) => StartOperation(ShowScreenshotAsync);
        _voices.Click += (_, _) => StartOperation(ShowVoicePickerAsync, quiet: true);
        controls.AddView(_live, new LinearLayout.LayoutParams(0, Dp(44), 1) { RightMargin = Dp(3) });
        controls.AddView(_screen, new LinearLayout.LayoutParams(0, Dp(44), 1) { RightMargin = Dp(3) });
        controls.AddView(_voices, new LinearLayout.LayoutParams(0, Dp(44), 1));
        column.AddView(controls, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(3) });
        _home = column;
        _root.AddView(_home);

        var screenshot = new FrameLayout(this) { Visibility = ViewStates.Gone };
        screenshot.SetBackgroundColor(Color.Black);
        _image = new ImageView(this) { ContentDescription = "VM screenshot" };
        _image.SetScaleType(ImageView.ScaleType.FitCenter);
        var safeArea = Dp(Math.Max(0, (Resources?.Configuration?.ScreenWidthDp ?? 200) * .12f));
        screenshot.AddView(_image, new FrameLayout.LayoutParams(-1, -1)
        {
            LeftMargin = safeArea, RightMargin = safeArea, TopMargin = Dp(28), BottomMargin = Dp(42)
        });
        var back = Control("Back", "Return to PersonaBot");
        back.Click += (_, _) => CloseScreenshot();
        screenshot.AddView(back, new FrameLayout.LayoutParams(Dp(76), Dp(44), GravityFlags.Bottom | GravityFlags.CenterHorizontal)
        {
            BottomMargin = Dp(10)
        });
        _shotPage = screenshot;
        _root.AddView(screenshot);
        SetContentView(_root);
        Say("Tap me to talk, or choose Live.");
        StartOperation(RefreshTargetAsync, quiet: true);
    }

    protected override void OnStop()
    {
        // The Wear speech activity can temporarily cover the watch app.
        if (_systemDictation == null) _work?.Cancel();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _work?.Cancel();
        _image?.SetImageDrawable(null);
        _shot?.Dispose();
        if (_work == null) _speech.Dispose();
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != MicrophoneRequest || _afterPermission is not { } live) return;
        _afterPermission = null;
        if (grantResults is [Permission.Granted]) StartVoice(live);
        else Say("Allow microphone access to talk to PersonaBot.");
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != DictationRequest) return;
        _systemDictation?.TrySetResult(resultCode == Result.Ok
            ? data?.GetStringArrayListExtra(RecognizerIntent.ExtraResults)?.FirstOrDefault()?.Trim() ?? ""
            : "");
    }

    private Button Control(string label, string description)
    {
        var button = new Button(this) { Text = label, ContentDescription = description, TextSize = 11 };
        button.SetTextColor(Accent);
        button.SetAllCaps(false);
        button.SetPadding(Dp(4), 0, Dp(4), 0);
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        var shape = new GradientDrawable();
        shape.SetColor(Color.Rgb(25, 37, 55));
        shape.SetCornerRadius(Dp(15));
        button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(70, 125, 226, 207)), shape, null);
        return button;
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private void Say(string text, bool reply = false)
    {
        _lastReply = reply ? text : null;
        _bubble.Text = text;
        _bubble.Clickable = reply;
    }

    private void StartVoice(bool live)
    {
        if (_work != null || _afterPermission != null) return;
        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            _afterPermission = live;
            RequestPermissions([Manifest.Permission.RecordAudio], MicrophoneRequest);
            return;
        }
        StartOperation(token => TalkAsync(live, token));
    }

    private async void StartOperation(Func<CancellationToken, Task> operation, bool quiet = false)
    {
        if (_work != null) return;
        using var work = new CancellationTokenSource();
        _work = work;
        _robot.Enabled = _screen.Enabled = _voices.Enabled = false;
        _live.Enabled = !quiet;
        _live.Text = quiet ? "Live" : "Stop";
        _live.ContentDescription = quiet ? "Start live voice" : "Stop waiting or end live voice";
        if (!quiet) Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        try { await operation(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (!IsDestroyed) Say("Stopped. Check the chat on your phone for any message already sent.");
        }
        catch (InvalidOperationException error) { if (!IsDestroyed) Say(error.Message); }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or Java.Lang.Exception or OperationCanceledException)
        {
            if (!IsDestroyed) Say("Couldn’t reach PersonaBot. Check your phone and try again.");
        }
        finally
        {
            _work = null;
            if (IsDestroyed) _speech.Dispose();
            if (!IsDestroyed)
            {
                Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
                _robot.Flight = 0;
                _live.Text = "Live";
                _live.ContentDescription = "Start live voice";
                _live.Enabled = _robot.Enabled = _screen.Enabled = _voices.Enabled = true;
            }
        }
    }

    private async Task<(string Phone, WearTarget Target)> FindTargetAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var phone = await _link.FindPhoneAsync(deadline.Token);
        var result = await _link.RequestAsync(phone, new("context"), deadline.Token);
        var target = result.Target ?? throw new InvalidOperationException("Open a PersonaBot chat on your phone first.");
        _destination.Text = $"{target.PcName} · {target.Title}";
        _robot.SetPersona(null, target.Colour);
        return (phone, target);
    }

    private async Task RefreshTargetAsync(CancellationToken token)
    {
        await FindTargetAsync(token);
    }

    private async Task TalkAsync(bool live, CancellationToken token)
    {
        Say("Finding your phone…");
        var (phone, target) = await FindTargetAsync(token);
        do
        {
            Say("Listening…");
            _robot.Flight = 0;
            var words = await ListenAsync(token);
            if (words.Length == 0)
            {
                Say("I didn’t hear anything. Tap me to try again.");
                return;
            }
            if (words.Length > 4000) throw new InvalidOperationException("Try a shorter message.");

            Say("Waiting for the bot…");
            _robot.Flight = .35f;
            var sent = await _link.RequestAsync(phone, new("send", target.Route, Guid.NewGuid(), words), token);
            if (sent.Turn == null) throw new IOException("No voice turn returned.");
            var answer = await WaitForAnswerAsync(phone, target.Route, sent.Turn, token);
            _robot.Flight = 0;
            Say(answer.Text is { Length: > 0 } text ? text : "The reply is in the chat on your phone.", reply: true);
            if (answer.Spoken is { Length: > 0 } spoken)
            {
                try { await _speech.SpeakAsync(spoken, token, _replyVoice); }
                catch (Exception error) when (error is InvalidOperationException or Java.Lang.Exception ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    // Keep the text reply available when the watch's speech engine is unavailable.
                    return;
                }
            }
        } while (live);
    }

    private async Task<WearReply> WaitForAnswerAsync(string phone, WearRoute route, WearTurn turn, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
                var reply = await _link.RequestAsync(phone, new("reply", route, Turn: turn), deadline.Token);
                if (!reply.Pending) return reply;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The reply is taking a while. Check the chat on your phone.");
        }
    }

    private async Task<string> ListenAsync(CancellationToken token)
    {
        using var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
        intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
        intent.PutExtra(RecognizerIntent.ExtraMaxResults, 1);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _systemDictation = result;
        try
        {
            StartActivityForResult(intent, DictationRequest);
            return await result.Task.WaitAsync(TimeSpan.FromMinutes(1), token);
        }
        catch (ActivityNotFoundException)
        {
            if ((OperatingSystem.IsAndroidVersionAtLeast(31) && SpeechRecognizer.IsOnDeviceRecognitionAvailable(this)) ||
                SpeechRecognizer.IsRecognitionAvailable(this))
                return await _speech.ListenAsync(token);
            throw new InvalidOperationException("Speech recognition is unavailable on this watch.");
        }
        catch (TimeoutException) { return ""; }
        finally { _systemDictation = null; }
    }

    private async Task ShowScreenshotAsync(CancellationToken token)
    {
        Say("Taking a VM screenshot…");
        var (phone, target) = await FindTargetAsync(token);
        var reply = await _link.RequestAsync(phone, new("shot", target.Route), token);
        if (reply.Jpeg is not { Length: > 0 } jpeg ||
            BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length) is not { } shot)
            throw new InvalidOperationException("The VM didn’t return a screenshot.");
        _image.SetImageBitmap(shot);
        _shot?.Dispose();
        _shot = shot;
        _shotPage.Visibility = ViewStates.Visible;
        _home.Visibility = ViewStates.Gone;
        Say("Tap me to talk, or choose Live.");
    }

    private void CloseScreenshot()
    {
        _shotPage.Visibility = ViewStates.Gone;
        _home.Visibility = ViewStates.Visible;
        _image.SetImageDrawable(null);
        _shot?.Dispose();
        _shot = null;
    }
}
