using System;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.Core.Director;

namespace AndroidHelper;

/// <summary>
/// Master address, port, shared key, this device's name, and how the app behaves.
///
/// The shared key must match the master's exactly or authentication fails - that is the
/// single most likely reason this app will not connect, so the field is plain text
/// rather than dots.
/// </summary>
[Activity(
    Label = "Director Settings",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    Exported = false)]
public class SettingsActivity : Activity
{
    private const int PaddingDip = 16;

    private DirectorSettings? _settings;
    private EditText? _serverField;
    private EditText? _portField;
    private EditText? _keyField;
    private EditText? _nameField;
    private EditText? _autoSendPauseField;
    private CheckBox? _autoSendField;
    private CheckBox? _wakeWordField;
    private EditText? _wakePhraseField;
    private CheckBox? _verboseField;
    private TextView? _deviceIdText;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("SettingsActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);

        _settings = DirectorApp.Settings(this);
        SetContentView(BuildLayout());

        AutomatonDebug.LogInfo("SettingsActivity.OnCreate: Exit");
    }

    private View BuildLayout()
    {
        AutomatonDebug.LogInfo("SettingsActivity.BuildLayout: Entry");

        if (_settings == null)
        {
            AutomatonDebug.LogError("SettingsActivity.BuildLayout: settings are null");
            throw new InvalidOperationException("Settings must be loaded before the layout is built.");
        }

        var padding = NeonTheme.Dip(this, PaddingDip);

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
        };
        root.SetPadding(padding, padding, padding, padding);

        root.AddView(NeonTheme.Heading(this, "Setup", NeonTheme.Magenta, 20f));
        root.AddView(Spacer(padding / 2));
        root.AddView(NeonTheme.Rule(this, NeonTheme.Magenta));

        root.AddView(Section("Link", NeonTheme.Cyan, padding));

        root.AddView(Label("Master address", padding));
        _serverField = Field(_settings.Server, InputTypes.TextVariationUri, NeonTheme.Cyan);
        root.AddView(_serverField);

        root.AddView(Label("Master port", padding));
        _portField = Field(_settings.Port > 0 ? _settings.Port.ToString() : string.Empty, InputTypes.ClassNumber, NeonTheme.Cyan);
        root.AddView(_portField);

        root.AddView(Label("Shared key", padding));
        _keyField = Field(_settings.SharedKey, InputTypes.TextVariationVisiblePassword, NeonTheme.Cyan);
        root.AddView(_keyField);

        root.AddView(Label("This device's name", padding));
        _nameField = Field(_settings.DeviceName, InputTypes.TextVariationPersonName, NeonTheme.Cyan);
        root.AddView(_nameField);

        root.AddView(Section("Auto-send", NeonTheme.Lime, padding));

        _autoSendField = Check("Send when I stop talking", _settings.AutoSendEnabled, padding);
        root.AddView(_autoSendField);

        root.AddView(Note(
            "With this on, the composed message is sent by itself once nothing has been "
            + "typed or dictated for the pause below. Recording, and waiting for a "
            + "transcript, both hold the countdown off.",
            padding));

        root.AddView(Label($"Pause before sending, in seconds ({FormatSeconds(DirectorSettings.AutoSendPauseMinimumMs)}–{FormatSeconds(DirectorSettings.AutoSendPauseMaximumMs)})", padding));
        _autoSendPauseField = Field(FormatSeconds(_settings.AutoSendPauseMs), InputTypes.NumberFlagDecimal, NeonTheme.Lime);
        _autoSendPauseField.InputType = InputTypes.ClassNumber | InputTypes.NumberFlagDecimal;
        root.AddView(_autoSendPauseField);

        root.AddView(Section("Wake word", NeonTheme.Cyan, padding));

        _wakeWordField = Check("Listen for the wake phrase", _settings.WakeWordEnabled, padding);
        root.AddView(_wakeWordField);

        root.AddView(Label("Wake phrase", padding));
        _wakePhraseField = Field(_settings.WakePhrase, InputTypes.TextVariationNormal, NeonTheme.Cyan);
        root.AddView(_wakePhraseField);

        root.AddView(Note(
            $"While the Director screen is open, on-device recognition listens for the configured phrase (default “{VoiceActivationDefaults.WakePhrase}”). " +
            "After the wake phrase, speak the request; a short pause transcribes and sends it. " +
            "Changes take effect when you return to the Director screen. Requires Android 12 or later and an installed offline speech language pack.",
            padding));

        root.AddView(Section("Diagnostics", NeonTheme.Violet, padding));

        _verboseField = Check("Verbose protocol logging", _settings.VerboseLogging, padding);
        root.AddView(_verboseField);

        var saveButton = NeonTheme.StylePill(this, new Button(this) { Text = "Save and reconnect" }, NeonTheme.Magenta, 14f);
        saveButton.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent);
        saveButton.Click += OnSaveClicked;
        root.AddView(Spacer(padding));
        root.AddView(saveButton);

        _deviceIdText = new TextView(this)
        {
            Text = $"Device id  {_settings.DeviceId}",
            TextSize = 10f
        };
        _deviceIdText.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        _deviceIdText.SetTextColor(NeonTheme.Dim);
        _deviceIdText.SetPadding(0, padding, 0, 0);
        root.AddView(_deviceIdText);

        var scroll = new ScrollView(this);
        scroll.Background = NeonTheme.PageBackground();
        scroll.AddView(root);

        // Same edge-to-edge treatment as the Director screen: without it the heading is
        // drawn under the status bar and the last field under the gesture handle. The
        // inner column already carries the design padding, so this one starts from zero.
        scroll.SetOnApplyWindowInsetsListener(new SystemBarPadding(0));

        AutomatonDebug.LogInfo("SettingsActivity.BuildLayout: Exit");
        return scroll;
    }

    private View Section(string title, Color accent, int padding)
    {
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(0, padding + padding / 2, 0, 0);
        column.AddView(NeonTheme.Heading(this, title, accent, 13f));
        return column;
    }

    private View Spacer(int height)
    {
        return new View(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, height)
        };
    }

    private TextView Label(string text, int padding)
    {
        var label = NeonTheme.Label(this, text);
        label.SetPadding(0, padding * 3 / 4, 0, padding / 4);
        return label;
    }

    private TextView Note(string text, int padding)
    {
        var note = new TextView(this)
        {
            Text = text,
            TextSize = 11f
        };
        note.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        note.SetTextColor(NeonTheme.Dim);
        note.SetPadding(0, padding / 3, 0, 0);
        return note;
    }

    private CheckBox Check(string text, bool value, int padding)
    {
        var box = new CheckBox(this)
        {
            Text = text,
            Checked = value,
            TextSize = 13f
        };
        box.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        box.SetTextColor(NeonTheme.Ink);
        box.SetPadding(box.PaddingLeft, padding / 2, 0, 0);
        return box;
    }

    private EditText Field(string value, InputTypes inputType, Color accent)
    {
        var field = new EditText(this)
        {
            Text = value ?? string.Empty,
            InputType = InputTypes.ClassText | inputType
        };
        field.SetSingleLine(true);
        return NeonTheme.StyleField(this, field, accent);
    }

    private static string FormatSeconds(int milliseconds)
    {
        return $"{milliseconds / 1000.0:0.#}";
    }

    private void OnSaveClicked(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("SettingsActivity.OnSaveClicked: Entry");

        if (_settings == null || _serverField == null || _portField == null || _keyField == null || _nameField == null)
        {
            AutomatonDebug.LogError("SettingsActivity.OnSaveClicked: fields are not built");
            return;
        }

        var server = _serverField.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(server))
        {
            Toast.MakeText(this, "Enter the master's address.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("SettingsActivity.OnSaveClicked: Exit - no server");
            return;
        }

        if (!int.TryParse(_portField.Text?.Trim(), out var port) || port <= 0 || port > 65535)
        {
            Toast.MakeText(this, "Enter a port between 1 and 65535.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("SettingsActivity.OnSaveClicked: Exit - bad port");
            return;
        }

        var sharedKey = _keyField.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sharedKey))
        {
            Toast.MakeText(this, "Enter the shared key. It must match the master's.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("SettingsActivity.OnSaveClicked: Exit - no shared key");
            return;
        }

        if (!TryReadAutoSendPause(out var pauseMs))
        {
            return;
        }

        _settings.Server = server;
        _settings.Port = port;
        _settings.SharedKey = sharedKey;
        _settings.DeviceName = _nameField.Text?.Trim() ?? string.Empty;
        _settings.AutoSendEnabled = _autoSendField?.Checked ?? false;
        _settings.AutoSendPauseMs = pauseMs;
        _settings.WakeWordEnabled = _wakeWordField?.Checked ?? false;
        _settings.WakePhrase = _wakePhraseField?.Text ?? string.Empty;
        _settings.VerboseLogging = _verboseField?.Checked ?? false;

        // The live socket authenticated with the old values, so it has to go.
        DirectorApp.ResetConnection();
        DirectorConnectionService.Ensure(this);

        AutomatonDebug.LogInfo($"SettingsActivity.OnSaveClicked: Exit - saved {server}:{port}, autoSend={_settings.AutoSendEnabled} at {pauseMs}ms, wakeWord={_settings.WakeWordEnabled}, wakePhrase='{_settings.WakePhrase}'");
        Toast.MakeText(this, "Saved. Reconnecting…", ToastLength.Short)?.Show();
        Finish();
    }

    /// <summary>
    /// Reads the pause field, in seconds, and reports it in milliseconds.
    ///
    /// Refuses rather than clamps: silently turning a typed 0.2 into 1 second leaves the
    /// user believing they set something they did not.
    /// </summary>
    private bool TryReadAutoSendPause(out int milliseconds)
    {
        milliseconds = DirectorSettings.AutoSendPauseDefaultMs;

        var raw = _autoSendPauseField?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            AutomatonDebug.LogInfo("SettingsActivity.TryReadAutoSendPause: empty, using the default");
            return true;
        }

        // Both cultures, because the box is filled in using the phone's own formatting -
        // "2,5" on a French phone - and a user may equally type the other one. Refusing a
        // number the app itself wrote into the field would be indefensible.
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var seconds)
            && !double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds))
        {
            Toast.MakeText(this, "The auto-send pause must be a number of seconds.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning($"SettingsActivity.TryReadAutoSendPause: '{raw}' is not a number");
            return false;
        }

        var asMilliseconds = (int)Math.Round(seconds * 1000.0);
        if (asMilliseconds < DirectorSettings.AutoSendPauseMinimumMs || asMilliseconds > DirectorSettings.AutoSendPauseMaximumMs)
        {
            Toast.MakeText(
                this,
                $"The auto-send pause must be between {FormatSeconds(DirectorSettings.AutoSendPauseMinimumMs)} and {FormatSeconds(DirectorSettings.AutoSendPauseMaximumMs)} seconds.",
                ToastLength.Long)?.Show();
            AutomatonDebug.LogWarning($"SettingsActivity.TryReadAutoSendPause: {asMilliseconds}ms is out of range");
            return false;
        }

        milliseconds = asMilliseconds;
        AutomatonDebug.LogInfo($"SettingsActivity.TryReadAutoSendPause: {milliseconds}ms");
        return true;
    }
}
