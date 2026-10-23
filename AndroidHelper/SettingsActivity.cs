using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Automaton.Core.Models;
using Automaton.Core.Services;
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

    // The connection, and which device the phone talks to (moved here from the Director screen).
    private DirectorSession? _session;
    private DirectorSlaveClient? _client;
    private View? _statusLamp;
    private TextView? _statusText;
    private Spinner? _targetSpinner;
    private NeonSpinnerAdapter? _targetAdapter;
    private List<ConnectedDeviceInfo> _targets = new();
    private bool _suppressTargetCallback;
    private CheckBox? _verboseField;
    private TextView? _deviceIdText;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("SettingsActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);

        _settings = DirectorApp.Settings(this);
        SetContentView(BuildLayout());
        _pages = new PageNavigator(this, DirectorPage.Settings);

        AutomatonDebug.LogInfo("SettingsActivity.OnCreate: Exit");
    }

    // Swiping between the screens: Settings | Director | Chat | VPS.
    private PageNavigator? _pages;

    /// <summary>Back: towards the Chat screen, the way it slides.</summary>
    public override void OnBackPressed()
    {
        if (_pages?.Back() != true)
        {
            base.OnBackPressed();
        }
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("SettingsActivity.OnResume: Entry");
        base.OnResume();
        _pages?.Reset();

        _client = DirectorApp.Client(this);
        _session = DirectorApp.Session(this);
        _session.ConnectionChanged += OnConnectionChanged;
        _session.DirectorDevicesChanged += OnDirectorDevicesChanged;
        RenderStatus(_client.LastState, _client.LastStatusMessage);
        RenderTargets(_session.DirectorDevices);
        AutomatonDebug.LogInfo("SettingsActivity.OnResume: Exit");
    }

    protected override void OnPause()
    {
        if (_session != null)
        {
            _session.ConnectionChanged -= OnConnectionChanged;
            _session.DirectorDevicesChanged -= OnDirectorDevicesChanged;
        }

        _pages?.Snapshot();
        base.OnPause();
    }

    private void OnConnectionChanged(DirectorConnectionState state, string message) =>
        RunOnUiThread(() => RenderStatus(state, message));

    private void OnDirectorDevicesChanged(IReadOnlyList<ConnectedDeviceInfo> devices) =>
        RunOnUiThread(() => RenderTargets(devices));

    /// <summary>The connection box: a lamp and a line, coloured by how the link stands.</summary>
    private void RenderStatus(DirectorConnectionState state, string message)
    {
        if (_statusText == null)
        {
            return;
        }

        var label = state switch
        {
            DirectorConnectionState.Connected => "Online",
            DirectorConnectionState.Connecting => "Connecting",
            DirectorConnectionState.Authenticating => "Authenticating",
            DirectorConnectionState.Retrying => "Reconnecting",
            DirectorConnectionState.Error => "Offline",
            _ => "Idle"
        };

        var colour = state switch
        {
            DirectorConnectionState.Connected => NeonTheme.Lime,
            DirectorConnectionState.Error => NeonTheme.Alarm,
            DirectorConnectionState.Retrying => NeonTheme.Amber,
            DirectorConnectionState.Connecting => NeonTheme.Amber,
            DirectorConnectionState.Authenticating => NeonTheme.Amber,
            _ => NeonTheme.Dim
        };

        _statusText.Text = string.IsNullOrWhiteSpace(message) ? label.ToUpperInvariant() : $"{label.ToUpperInvariant()} · {message}";
        _statusText.SetTextColor(colour);

        if (_statusLamp == null)
        {
            return;
        }

        var lamp = new Android.Graphics.Drawables.GradientDrawable();
        lamp.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
        lamp.SetColor(colour);
        _statusLamp.Background = lamp;
    }

    /// <summary>
    /// "Talking to": the devices that host a Director. Opening a chat on another device moves it
    /// there too (the phone talks to the device whose chat is open).
    /// </summary>
    private void RenderTargets(IReadOnlyList<ConnectedDeviceInfo>? devices)
    {
        if (_targetAdapter == null || _targetSpinner == null || _session == null)
        {
            return;
        }

        _targets = (devices ?? []).ToList();
        _suppressTargetCallback = true;
        try
        {
            _targetAdapter.Clear();
            if (_targets.Count == 0)
            {
                _targetAdapter.Add("No Automaton device available");
                _targetAdapter.NotifyDataSetChanged();
                AutomatonDebug.LogInfo("SettingsActivity.RenderTargets: no devices can host a Director");
                return;
            }

            foreach (var device in _targets)
            {
                _targetAdapter.Add($"{device.DeviceName} ({device.Role})");
            }

            _targetAdapter.NotifyDataSetChanged();
            var index = _targets.FindIndex(d => string.Equals(d.DeviceId, _session.TargetDeviceId, StringComparison.Ordinal));
            if (index < 0)
            {
                index = 0;
                _session.TargetDeviceId = _targets[0].DeviceId;
            }

            _targetSpinner.SetSelection(index);
            AutomatonDebug.LogInfo($"SettingsActivity.RenderTargets: {_targets.Count} device(s), selected index {index}");
        }
        finally
        {
            _suppressTargetCallback = false;
        }
    }

    private void OnTargetSelected(object? sender, AdapterView.ItemSelectedEventArgs e)
    {
        if (_suppressTargetCallback || _session == null || e.Position < 0 || e.Position >= _targets.Count)
        {
            return;
        }

        var chosen = _targets[e.Position];
        AutomatonDebug.LogInfo($"SettingsActivity.OnTargetSelected: {chosen.DeviceName} ({chosen.DeviceId})");
        _session.TargetDeviceId = chosen.DeviceId;
    }

    public override bool DispatchTouchEvent(MotionEvent? e) =>
        _pages != null ? _pages.Dispatch(e, ev => base.DispatchTouchEvent(ev)) : base.DispatchTouchEvent(e);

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

        root.AddView(PageNavigator.Indicator(this, DirectorPage.Settings));
        root.AddView(NeonTheme.Heading(this, "Setup", NeonTheme.Magenta, 20f));
        root.AddView(Spacer(padding / 2));
        root.AddView(NeonTheme.Rule(this, NeonTheme.Magenta));

        root.AddView(Section("Connection", NeonTheme.Lime, padding));
        root.AddView(BuildStatusStrip(padding));
        root.AddView(Label("Talking to", padding));
        _targetAdapter = new NeonSpinnerAdapter(this);
        _targetSpinner = new Spinner(this)
        {
            Adapter = _targetAdapter,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        };
        _targetSpinner.Background = NeonTheme.PanelBox(this, NeonTheme.Cyan, 8f);
        _targetSpinner.SetPadding(padding / 2, padding / 3, padding / 2, padding / 3);
        _targetSpinner.ItemSelected += OnTargetSelected;
        root.AddView(_targetSpinner);

        root.AddView(Section("Link", NeonTheme.Cyan, padding));

        root.AddView(Label("Master address", padding));
        _serverField = Field(_settings.Server, InputTypes.TextVariationUri, NeonTheme.Cyan);
        root.AddView(_serverField);

        root.AddView(Label("Master port", padding));
        _portField = Field(_settings.Port > 0 ? _settings.Port.ToString() : string.Empty, InputTypes.ClassNumber, NeonTheme.Cyan);
        root.AddView(_portField);

        root.AddView(Label("Shared key", padding));
        // Starred out: it opens the master, and a phone is held up in front of people.
        _keyField = Field(_settings.SharedKey, InputTypes.TextVariationPassword, NeonTheme.Cyan);
        _keyField.TransformationMethod = Android.Text.Method.PasswordTransformationMethod.Instance;
        root.AddView(_keyField);

        root.AddView(Label("This device's name", padding));
        _nameField = Field(_settings.DeviceName, InputTypes.TextVariationPersonName, NeonTheme.Cyan);
        root.AddView(_nameField);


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

    private View BuildStatusStrip(int padding)
    {
        var strip = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        strip.SetGravity(GravityFlags.CenterVertical);
        strip.Background = NeonTheme.PanelBox(this, NeonTheme.Dim, 8f);
        strip.SetPadding(padding / 2, padding / 2, padding / 2, padding / 2);

        var lampSize = NeonTheme.Dip(this, 10f);
        _statusLamp = new View(this) { LayoutParameters = new LinearLayout.LayoutParams(lampSize, lampSize) };
        strip.AddView(_statusLamp);

        _statusText = new TextView(this)
        {
            TextSize = 12f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _statusText.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        _statusText.SetPadding(padding / 2, 0, 0, 0);
        strip.AddView(_statusText);

        var wrapper = new LinearLayout(this) { Orientation = Orientation.Vertical };
        wrapper.SetPadding(0, padding / 2, 0, 0);
        wrapper.AddView(strip);
        return wrapper;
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
        DirectorConnectionService.Ensure(this);

        AutomatonDebug.LogInfo($"SettingsActivity.OnSaveClicked: Exit - saved {server}:{port}, name='{_settings.DeviceName}'");
        Toast.MakeText(this, "Saved. Reconnecting…", ToastLength.Short)?.Show();
        if (_pages?.Back() != true)
        {
            Finish();
        }
    }

}
