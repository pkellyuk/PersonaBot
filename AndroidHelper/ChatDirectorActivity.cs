using System;
using System.Collections.Generic;
using System.Linq;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The Director screen: the same interaction as the Windows Director's composer.
///
/// Hold the button to dictate; the words are appended to an editable box. Correct them
/// by hand, dictate more, type if you prefer. Nothing reaches the Director until Send.
/// Clear throws the box away.
///
/// The target picker at the top decides which device answers - the master is not
/// assumed to be the one running the Director.
/// </summary>
[Activity(
    Label = "Automaton Director",
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public class ChatDirectorActivity : Activity
{
    private const int PaddingDip = 12;
    private const int RecordAudioRequestCode = 4001;
    private const int TranscriptLimit = 200;

    private DirectorSlaveClient? _client;
    private DirectorSession? _session;
    private DirectorAudio? _audio;

    private TextView? _statusText;
    private Spinner? _targetSpinner;
    private ArrayAdapter<string>? _targetAdapter;
    private List<ConnectedDeviceInfo> _targets = new();
    private bool _suppressTargetCallback;

    private EditText? _composer;
    private Button? _sendButton;
    private Button? _clearButton;
    private Button? _talkButton;
    private TextView? _dictationHint;

    private ListView? _transcriptList;
    private ArrayAdapter<string>? _transcriptAdapter;
    private readonly List<string> _transcript = new();

    private bool _isRecording;
    private DateTime _recordingStartedUtc;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);

        SetContentView(BuildLayout());

        _audio = DirectorApp.Audio();
        _client = DirectorApp.Client(this);
        _session = DirectorApp.Session(this);

        Subscribe();
        RenderTargets(_session.DirectorDevices);
        RenderStatus(DirectorConnectionState.Idle, "Starting…");

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Entry");
        base.OnResume();

        // Settings may have replaced the connection while we were away.
        var current = DirectorApp.Client(this);
        if (!ReferenceEquals(current, _client))
        {
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: connection was replaced, rebinding");
            Unsubscribe();
            _client = current;
            _session = DirectorApp.Session(this);
            Subscribe();
            RenderTargets(_session.DirectorDevices);
        }

        var settings = DirectorApp.Settings(this);
        if (!settings.IsComplete)
        {
            RenderStatus(DirectorConnectionState.Idle, "Not configured. Open Settings and enter the master address, port and shared key.");
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Exit - settings incomplete");
            return;
        }

        _client!.Start();
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Exit - client started");
    }

    protected override void OnDestroy()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnDestroy: Entry");

        // The connection belongs to the process, not to this activity, so it is left
        // running: a rotation must not cost a reconnect and a re-attach.
        Unsubscribe();
        base.OnDestroy();

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnDestroy: Exit");
    }

    private void Subscribe()
    {
        if (_session == null)
        {
            return;
        }

        _session.ConnectionChanged += OnConnectionChanged;
        _session.DirectorDevicesChanged += OnDirectorDevicesChanged;
        _session.DictationAppended += OnDictationAppended;
        _session.DictationFailed += OnDictationFailed;
        _session.DictationPendingChanged += OnDictationPendingChanged;
        _session.DirectorSaid += OnDirectorSaid;
        _session.DirectorEvent += OnDirectorEvent;
        _session.AttachResult += OnAttachResult;
    }

    private void Unsubscribe()
    {
        if (_session == null)
        {
            return;
        }

        _session.ConnectionChanged -= OnConnectionChanged;
        _session.DirectorDevicesChanged -= OnDirectorDevicesChanged;
        _session.DictationAppended -= OnDictationAppended;
        _session.DictationFailed -= OnDictationFailed;
        _session.DictationPendingChanged -= OnDictationPendingChanged;
        _session.DirectorSaid -= OnDirectorSaid;
        _session.DirectorEvent -= OnDirectorEvent;
        _session.AttachResult -= OnAttachResult;
    }

    private View BuildLayout()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.BuildLayout: Entry");

        var padding = (int)(PaddingDip * Resources!.DisplayMetrics!.Density);

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent)
        };
        root.SetPadding(padding, padding, padding, padding);

        // Row: target picker and settings.
        var topRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };

        _targetAdapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, new List<string>());
        _targetAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _targetSpinner = new Spinner(this)
        {
            Adapter = _targetAdapter,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _targetSpinner.ItemSelected += OnTargetSelected;
        topRow.AddView(_targetSpinner);

        var settingsButton = new Button(this) { Text = "Settings" };
        settingsButton.Click += (_, _) => StartActivity(new Intent(this, typeof(SettingsActivity)));
        topRow.AddView(settingsButton);

        root.AddView(topRow);

        _statusText = new TextView(this) { TextSize = 13 };
        _statusText.SetPadding(0, padding / 2, 0, padding / 2);
        root.AddView(_statusText);

        // The composed message. Editable by hand on purpose: dictation is rarely
        // perfect, and fixing one word should not mean saying the whole thing again.
        _composer = new EditText(this)
        {
            Hint = "Dictate or type, then press Send",
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                (int)(110 * Resources.DisplayMetrics.Density))
        };
        _composer.SetSingleLine(false);
        _composer.InputType = Android.Text.InputTypes.ClassText
            | Android.Text.InputTypes.TextFlagMultiLine
            | Android.Text.InputTypes.TextFlagCapSentences;
        root.AddView(_composer);

        _dictationHint = new TextView(this) { TextSize = 12, Text = string.Empty };
        _dictationHint.SetPadding(0, padding / 4, 0, 0);
        root.AddView(_dictationHint);

        var buttonRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        buttonRow.SetPadding(0, padding / 2, 0, 0);

        _clearButton = new Button(this)
        {
            Text = "Clear",
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _clearButton.Click += OnClearClicked;
        buttonRow.AddView(_clearButton);

        _sendButton = new Button(this)
        {
            Text = "Send",
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _sendButton.Click += OnSendClicked;
        buttonRow.AddView(_sendButton);

        root.AddView(buttonRow);

        _talkButton = new Button(this)
        {
            Text = "HOLD TO TALK",
            TextSize = 18,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                (int)(72 * Resources.DisplayMetrics.Density))
        };
        _talkButton.Touch += OnTalkButtonTouch;
        root.AddView(_talkButton);

        var transcriptHeader = new TextView(this) { Text = "Conversation", TextSize = 14 };
        transcriptHeader.SetTypeface(null, TypefaceStyle.Bold);
        transcriptHeader.SetPadding(0, padding, 0, padding / 4);
        root.AddView(transcriptHeader);

        // Built from an empty list and only ever changed through Add/Clear: an
        // ArrayAdapter copies the collection it is handed into its own Java-side list,
        // so appending to the C# list behind its back updates nothing on screen.
        _transcriptAdapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleListItem1, new List<string>());
        _transcriptList = new ListView(this)
        {
            Adapter = _transcriptAdapter,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                0,
                1f)
        };
        root.AddView(_transcriptList);

        AutomatonDebug.LogInfo("ChatDirectorActivity.BuildLayout: Exit");
        return root;
    }

    private void OnTalkButtonTouch(object? sender, View.TouchEventArgs e)
    {
        if (e?.Event == null)
        {
            return;
        }

        switch (e.Event.Action)
        {
            case MotionEventActions.Down:
                e.Handled = true;
                BeginRecording();
                break;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                e.Handled = true;
                EndRecording(e.Event.Action == MotionEventActions.Cancel);
                break;

            default:
                e.Handled = false;
                break;
        }
    }

    private void BeginRecording()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.BeginRecording: Entry");

        if (_audio == null || _isRecording)
        {
            AutomatonDebug.LogWarning("ChatDirectorActivity.BeginRecording: Exit - already recording or no audio");
            return;
        }

        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            AutomatonDebug.LogInfo("ChatDirectorActivity.BeginRecording: Exit - requesting microphone permission");
            RequestPermissions([Manifest.Permission.RecordAudio], RecordAudioRequestCode);
            return;
        }

        if (_session?.IsAttached != true)
        {
            Toast.MakeText(this, "Not connected to a Director yet.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("ChatDirectorActivity.BeginRecording: Exit - not attached");
            return;
        }

        // The reply is not worth hearing over your own next sentence.
        _audio.StopPlayback();

        if (!_audio.StartCapture())
        {
            Toast.MakeText(this, "Could not open the microphone.", ToastLength.Short)?.Show();
            AutomatonDebug.LogError("ChatDirectorActivity.BeginRecording: Exit - capture refused");
            return;
        }

        _isRecording = true;
        _recordingStartedUtc = DateTime.UtcNow;

        if (_talkButton != null)
        {
            _talkButton.Text = "● RECORDING — RELEASE TO ADD";
        }

        AutomatonDebug.LogInfo("ChatDirectorActivity.BeginRecording: Exit - recording");
    }

    private void EndRecording(bool cancelled)
    {
        AutomatonDebug.LogInfo($"ChatDirectorActivity.EndRecording: Entry - cancelled={cancelled}");

        if (_audio == null || !_isRecording)
        {
            AutomatonDebug.LogWarning("ChatDirectorActivity.EndRecording: Exit - was not recording");
            return;
        }

        _isRecording = false;
        var durationMs = (int)(DateTime.UtcNow - _recordingStartedUtc).TotalMilliseconds;

        if (_talkButton != null)
        {
            _talkButton.Text = "HOLD TO TALK";
        }

        _ = FinishRecordingAsync(cancelled, durationMs);

        AutomatonDebug.LogInfo("ChatDirectorActivity.EndRecording: Exit");
    }

    private async System.Threading.Tasks.Task FinishRecordingAsync(bool cancelled, int durationMs)
    {
        try
        {
            var wav = await _audio!.StopCaptureAsync();

            if (cancelled)
            {
                AutomatonDebug.LogInfo("ChatDirectorActivity.FinishRecordingAsync: cancelled, discarding");
                return;
            }

            if (wav == null)
            {
                RunOnUiThread(() => SetDictationHint("That was too short to hear."));
                return;
            }

            RunOnUiThread(() => SetDictationHint("Transcribing…"));
            await _session!.DictateAsync(wav, durationMs);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatDirectorActivity.FinishRecordingAsync: {ex.Message}");
            RunOnUiThread(() => SetDictationHint("Could not send that recording."));
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        if (requestCode != RecordAudioRequestCode)
        {
            return;
        }

        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        AutomatonDebug.LogInfo($"ChatDirectorActivity.OnRequestPermissionsResult: microphone granted={granted}");

        SetDictationHint(granted
            ? "Microphone ready. Hold the button to talk."
            : "Dictation needs microphone permission.");
    }

    private void OnSendClicked(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnSendClicked: Entry");

        var text = _composer?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("ChatDirectorActivity.OnSendClicked: Exit - nothing composed");
            return;
        }

        if (_session?.IsAttached != true)
        {
            Toast.MakeText(this, "Not connected to a Director.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("ChatDirectorActivity.OnSendClicked: Exit - not attached");
            return;
        }

        // Cleared immediately: the message is gone from here either way, and leaving it
        // behind invites sending the same thing twice.
        _composer!.Text = string.Empty;
        AppendTranscript("You", text);

        _ = _session.SendAsync(text);

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnSendClicked: Exit");
    }

    private void OnClearClicked(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnClearClicked: Entry");

        // Local only. Nothing was ever sent, so there is nothing to tell the host.
        if (_composer != null)
        {
            _composer.Text = string.Empty;
        }

        SetDictationHint(string.Empty);
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnClearClicked: Exit");
    }

    private void OnTargetSelected(object? sender, AdapterView.ItemSelectedEventArgs e)
    {
        if (_suppressTargetCallback || _session == null)
        {
            return;
        }

        if (e.Position < 0 || e.Position >= _targets.Count)
        {
            return;
        }

        var chosen = _targets[e.Position];
        AutomatonDebug.LogInfo($"ChatDirectorActivity.OnTargetSelected: {chosen.DeviceName} ({chosen.DeviceId})");

        // The composed message survives on purpose - realising a command belongs on the
        // other machine should not cost you the sentence you just dictated.
        _session.TargetDeviceId = chosen.DeviceId;
        AppendTranscript("—", $"Talking to {chosen.DeviceName}");
    }

    private void OnConnectionChanged(DirectorConnectionState state, string message)
    {
        RunOnUiThread(() => RenderStatus(state, message));
    }

    private void OnDirectorDevicesChanged(IReadOnlyList<ConnectedDeviceInfo> devices)
    {
        RunOnUiThread(() => RenderTargets(devices));
    }

    private void OnDictationAppended(string text)
    {
        RunOnUiThread(() =>
        {
            if (_composer == null)
            {
                return;
            }

            var existing = _composer.Text ?? string.Empty;
            var separator = string.IsNullOrWhiteSpace(existing) || existing.EndsWith(' ') ? string.Empty : " ";
            _composer.Text = existing + separator + text;
            _composer.SetSelection(_composer.Text!.Length);

            SetDictationHint(string.Empty);
        });
    }

    private void OnDictationFailed(string reason)
    {
        RunOnUiThread(() => SetDictationHint(reason));
    }

    private void OnDictationPendingChanged(int pending)
    {
        RunOnUiThread(() =>
        {
            if (pending <= 0)
            {
                return;
            }

            SetDictationHint(pending == 1 ? "Transcribing…" : $"Transcribing {pending} recordings…");
        });
    }

    private void OnDirectorSaid(string text)
    {
        RunOnUiThread(() => AppendTranscript("Director", text));
    }

    private void OnDirectorEvent(string kind, string text)
    {
        RunOnUiThread(() =>
        {
            if (string.Equals(kind, DirectorEventKinds.Status, StringComparison.Ordinal))
            {
                SetDictationHint(text);
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            AppendTranscript("Worker", text);
        });
    }

    private void OnAttachResult(bool accepted, string message)
    {
        RunOnUiThread(() =>
        {
            AutomatonDebug.LogInfo($"ChatDirectorActivity.OnAttachResult: accepted={accepted}");
            AppendTranscript("—", message);

            if (!accepted)
            {
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
            }
        });
    }

    private void RenderStatus(DirectorConnectionState state, string message)
    {
        if (_statusText == null)
        {
            return;
        }

        var label = state switch
        {
            DirectorConnectionState.Connected => "Connected",
            DirectorConnectionState.Connecting => "Connecting…",
            DirectorConnectionState.Authenticating => "Authenticating…",
            DirectorConnectionState.Retrying => "Reconnecting…",
            DirectorConnectionState.Error => "Not connected",
            _ => "Idle"
        };

        _statusText.Text = $"{label} · {message}";
        _statusText.SetTextColor(state switch
        {
            DirectorConnectionState.Connected => Color.ParseColor("#1B7F3B"),
            DirectorConnectionState.Error => Color.ParseColor("#B00020"),
            _ => Color.ParseColor("#555555")
        });
    }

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
                _targetAdapter.Add("No Director available");
                _targetAdapter.NotifyDataSetChanged();
                AutomatonDebug.LogInfo("ChatDirectorActivity.RenderTargets: no devices can host a Director");
                return;
            }

            foreach (var device in _targets)
            {
                _targetAdapter.Add($"{device.DeviceName} ({device.Role})");
            }

            _targetAdapter.NotifyDataSetChanged();

            // Keep the chosen device selected across topology updates; fall back to the
            // first available one when it disappears.
            var index = _targets.FindIndex(d =>
                string.Equals(d.DeviceId, _session.TargetDeviceId, StringComparison.Ordinal));

            if (index < 0)
            {
                index = 0;
                _session.TargetDeviceId = _targets[0].DeviceId;
            }

            _targetSpinner.SetSelection(index);
            AutomatonDebug.LogInfo($"ChatDirectorActivity.RenderTargets: {_targets.Count} device(s), selected index {index}");
        }
        finally
        {
            _suppressTargetCallback = false;
        }
    }

    private void SetDictationHint(string text)
    {
        if (_dictationHint == null)
        {
            return;
        }

        _dictationHint.Text = text ?? string.Empty;
    }

    private void AppendTranscript(string who, string text)
    {
        if (_transcriptAdapter == null || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _transcript.Add($"{who}: {text}");

        if (_transcript.Count <= TranscriptLimit)
        {
            _transcriptAdapter.Add(_transcript[^1]);
        }
        else
        {
            // A phone left running for a day should not grow an unbounded list. Trimming
            // is rare enough that rebuilding the adapter's contents is cheaper than
            // keeping a second removal path correct.
            while (_transcript.Count > TranscriptLimit)
            {
                _transcript.RemoveAt(0);
            }

            _transcriptAdapter.Clear();
            foreach (var line in _transcript)
            {
                _transcriptAdapter.Add(line);
            }
        }

        _transcriptAdapter.NotifyDataSetChanged();
        _transcriptList?.SmoothScrollToPosition(_transcript.Count - 1);
    }
}
