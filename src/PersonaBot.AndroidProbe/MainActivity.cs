using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace PersonaBot.AndroidProbe;

/// <summary>
/// Shows the probe log on screen and runs whatever action an intent asks for. Runs happen on
/// <see cref="ProbeService"/>, one at a time, so a long apt install neither blocks the UI thread
/// nor depends on the activity staying in the foreground.
/// </summary>
[Activity(Name = "com.personabot.probe.MainActivity", Label = "PersonaBot Probe", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed class MainActivity : Activity
{
    private TextView? _text;
    private ScrollView? _scroll;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        _text = new TextView(this) { TextSize = 11 };
        _text.SetTextIsSelectable(true);
        _scroll = new ScrollView(this);
        _scroll.AddView(_text);
        SetContentView(_scroll);
        ProbeLog.LineWritten += OnLine;
        OnLine("PersonaBot probe ready. Send intents with --es action env|exec|extract|sh|proot.");
        Start(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Start(intent);
    }

    protected override void OnDestroy()
    {
        ProbeLog.LineWritten -= OnLine;
        base.OnDestroy();
    }

    private void Start(Intent? intent)
    {
        if (intent == null)
        {
            return;
        }
        ProbeService.Enqueue(this, intent);
    }

    private void OnLine(string line)
    {
        RunOnUiThread(() =>
        {
            if (_text == null)
            {
                return;
            }
            var current = _text.Text ?? "";
            if (current.Length > 60000)
            {
                current = current[^40000..];
            }
            _text.Text = current + line + "\n";
            _scroll?.Post(() => _scroll.FullScroll(FocusSearchDirection.Down));
        });
    }
}
