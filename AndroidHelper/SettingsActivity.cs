using System;
using Android.App;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Master address, port, shared key and this device's name.
///
/// The shared key must match the master's exactly or authentication fails - that is the
/// single most likely reason this app will not connect, so the field is plain text
/// rather than dots.
/// </summary>
[Activity(
    Label = "Director Settings",
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    Exported = false)]
public class SettingsActivity : Activity
{
    private const int PaddingDip = 16;

    private DirectorSettings? _settings;
    private EditText? _serverField;
    private EditText? _portField;
    private EditText? _keyField;
    private EditText? _nameField;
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

        var padding = (int)(PaddingDip * Resources!.DisplayMetrics!.Density);

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent)
        };
        root.SetPadding(padding, padding, padding, padding);

        root.AddView(Label("Master address", padding));
        _serverField = Field(_settings.Server, InputTypes.TextVariationUri);
        root.AddView(_serverField);

        root.AddView(Label("Master port", padding));
        _portField = Field(_settings.Port > 0 ? _settings.Port.ToString() : string.Empty, InputTypes.ClassNumber);
        root.AddView(_portField);

        root.AddView(Label("Shared key", padding));
        _keyField = Field(_settings.SharedKey, InputTypes.TextVariationVisiblePassword);
        root.AddView(_keyField);

        root.AddView(Label("This device's name", padding));
        _nameField = Field(_settings.DeviceName, InputTypes.TextVariationPersonName);
        root.AddView(_nameField);

        _verboseField = new CheckBox(this)
        {
            Text = "Verbose protocol logging",
            Checked = _settings.VerboseLogging
        };
        _verboseField.SetPadding(0, padding, 0, 0);
        root.AddView(_verboseField);

        var saveButton = new Button(this) { Text = "Save and reconnect" };
        saveButton.Click += OnSaveClicked;
        saveButton.SetPadding(0, padding, 0, 0);
        root.AddView(saveButton);

        _deviceIdText = new TextView(this)
        {
            Text = $"Device id: {_settings.DeviceId}",
            TextSize = 12
        };
        _deviceIdText.SetPadding(0, padding, 0, 0);
        root.AddView(_deviceIdText);

        var scroll = new ScrollView(this);
        scroll.AddView(root);

        AutomatonDebug.LogInfo("SettingsActivity.BuildLayout: Exit");
        return scroll;
    }

    private TextView Label(string text, int padding)
    {
        var label = new TextView(this)
        {
            Text = text,
            TextSize = 13
        };
        label.SetPadding(0, padding / 2, 0, 0);
        return label;
    }

    private EditText Field(string value, InputTypes inputType)
    {
        return new EditText(this)
        {
            Text = value ?? string.Empty,
            InputType = InputTypes.ClassText | inputType
        };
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

        _settings.Server = server;
        _settings.Port = port;
        _settings.SharedKey = sharedKey;
        _settings.DeviceName = _nameField.Text?.Trim() ?? string.Empty;
        _settings.VerboseLogging = _verboseField?.Checked ?? false;

        // The live socket authenticated with the old values, so it has to go.
        DirectorApp.ResetConnection();

        AutomatonDebug.LogInfo($"SettingsActivity.OnSaveClicked: Exit - saved {server}:{port}");
        Toast.MakeText(this, "Saved. Reconnecting…", ToastLength.Short)?.Show();
        Finish();
    }
}
