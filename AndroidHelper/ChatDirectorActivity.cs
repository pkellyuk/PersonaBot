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
using Automaton.Core.Director;
using Automaton.Core.Voice;

namespace AndroidHelper;

/// <summary>
/// The Director screen: the same interaction as the Windows Director's composer.
///
/// Hold the button to dictate; the words are appended to an editable box. Correct them
/// by hand, dictate more, type if you prefer. Nothing reaches the Director until Send -
/// unless auto-send is armed, in which case a long enough pause presses Send for you.
///
/// The target picker at the top decides which device answers - the master is not
/// assumed to be the one running the Director.
/// </summary>
[Activity(
    Label = "Automaton Director",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public class ChatDirectorActivity : Activity
{
    private const int PaddingDip = 14;
    private const int RecordAudioRequestCode = 4001;
    private const int PostNotificationsRequestCode = 4002;
    private const int TranscriptLimit = 200;

    /// <summary>
    /// How often the auto-send countdown redraws. Fine enough that the number on screen
    /// looks live, coarse enough that it is not a tenth of a frame's work every frame.
    /// </summary>
    private const int AutoSendTickMs = 100;

    private DirectorSlaveClient? _client;
    private DirectorSession? _session;
    private DirectorAudio? _audio;
    private IVoiceActivationService? _wakeActivation;

    private TextView? _statusText;
    private View? _statusLamp;
    private Spinner? _targetSpinner;
    private ArrayAdapter<string>? _targetAdapter;
    private List<ConnectedDeviceInfo> _targets = new();
    private bool _suppressTargetCallback;

    private View? _root;

    /// <summary>
    /// The band of context at the top - who we are, whether we are connected, and which
    /// device answers. Folded away while the keyboard is up, where the screen has room
    /// for the conversation and the controls but not for all three.
    /// </summary>
    private readonly List<View> _contextViews = new();

    private EditText? _composer;
    private Button? _sendButton;
    private Button? _clearButton;
    private Button? _autoSendButton;
    private TextView? _autoSendStatus;
    private Button? _liveButton;
    private DirectorLiveController? _live;
    private string _liveLine = string.Empty;
    private NeonTalkButton? _talkButton;
    private TextView? _dictationHint;

    private ListView? _transcriptList;
    private TranscriptAdapter? _transcriptAdapter;
    private int _transcriptCount;

    private bool _isRecording;
    private bool _isResumed;
    private bool _wakeTriggeredCapture;
    private bool _sendWakeTranscript;
    private bool _recordAudioPermissionRequested;
    private int _wakeResumeGeneration;
    private DateTime _recordingStartedUtc;

    private KeyboardWatcher? _keyboardWatcher;

    private readonly Handler _handler = new(Looper.MainLooper!);
    private RunnableAction? _autoSendTick;

    /// <summary>
    /// When the composed message goes by itself, on the monotonic clock. Zero means no
    /// countdown is running. Monotonic on purpose - a wall clock that jumps when the
    /// network time arrives would send early or never.
    /// </summary>
    private long _autoSendDeadline;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);

        _autoSendTick = new RunnableAction(OnAutoSendTick);

        SetContentView(BuildLayout());

        if (_root != null)
        {
            _keyboardWatcher = KeyboardWatcher.Attach(_root, SetTypingMode);
        }

        _audio = DirectorApp.Audio(this);
        _wakeActivation = new AndroidWakeWordActivation(this, DirectorApp.Settings(this).WakePhrase);
        _client = DirectorApp.Client(this);
        _session = DirectorApp.Session(this);
        _live = DirectorApp.Live(this);

        Subscribe();
        SubscribeWakeActivation();
        SubscribeLive();
        RenderTargets(_session.DirectorDevices);
        RenderStatus(DirectorConnectionState.Idle, "Starting…");
        RenderAutoSendButton();

        // Left in Chat mode last time: straight back to the chat.
        if (DirectorApp.Settings(this).ChatMode)
        {
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnCreate: Chat mode was on; opening the chat");
            StartActivity(new Intent(this, typeof(ChatActivity)));
        }

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Entry");
        base.OnResume();
        _isResumed = true;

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

        RenderAutoSendButton();
        RenderLive();

        var settings = DirectorApp.Settings(this);
        if (!settings.IsComplete)
        {
            RenderStatus(DirectorConnectionState.Idle, "Not configured. Open Settings and enter the master address, port and shared key.");
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Exit - settings incomplete");
            return;
        }

        AskForNotificationPermission();

        // The service is what keeps the socket alive once this screen is gone; starting
        // it here rather than in the service's own code keeps the "am I configured yet"
        // decision in one place.
        DirectorConnectionService.Ensure(this);

        _client!.Start();

        // Coming back to the app is the strongest hint there is that the user wants a
        // working connection now, so a backoff in progress is cut short.
        _client.Nudge("the Director screen came to the front");

        TouchAutoSend();
        StartWakeActivationIfEligible(requestPermission: true);

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnResume: Exit - client started");
    }

    protected override void OnPause()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnPause: Entry");
        _isResumed = false;
        Interlocked.Increment(ref _wakeResumeGeneration);
        _wakeTriggeredCapture = false;
        _sendWakeTranscript = false;
        _wakeActivation?.Stop();
        if (_isRecording)
        {
            EndRecording(cancelled: true);
        }

        // A countdown that fires while the app is off screen would send a message the
        // user walked away from mid-sentence.
        CancelAutoSend();
        base.OnPause();

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnPause: Exit");
    }

    protected override void OnDestroy()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnDestroy: Entry");

        // The connection belongs to the process, not to this activity, so it is left
        // running: a rotation must not cost a reconnect and a re-attach.
        CancelAutoSend();
        Unsubscribe();
        UnsubscribeLive();
        UnsubscribeWakeActivation();
        _wakeActivation?.Dispose();
        _wakeActivation = null;

        _keyboardWatcher?.Detach();
        _keyboardWatcher = null;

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

        if (_audio != null)
        {
            _audio.PlaybackProblem += OnPlaybackProblem;
        }
    }

    private void Unsubscribe()
    {
        if (_audio != null)
        {
            _audio.PlaybackProblem -= OnPlaybackProblem;
        }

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

    private void SubscribeWakeActivation()
    {
        if (_wakeActivation == null)
        {
            return;
        }

        _wakeActivation.StateChanged += OnWakeActivationStateChanged;
        _wakeActivation.Activated += OnWakePhraseDetected;
    }

    private void UnsubscribeWakeActivation()
    {
        if (_wakeActivation == null)
        {
            return;
        }

        _wakeActivation.StateChanged -= OnWakeActivationStateChanged;
        _wakeActivation.Activated -= OnWakePhraseDetected;
    }

    private View BuildLayout()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.BuildLayout: Entry");

        var padding = NeonTheme.Dip(this, PaddingDip);

        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent)
        };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);

        // From Android 15 an app targeting SDK 35 or later is laid out edge to edge
        // whether it asks to be or not, so the window runs behind the status bar and the
        // gesture handle. Without this the heading sits under the clock. The insets are
        // added to the design padding rather than replacing it.
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        // Somewhere for the focus to go when the composer gives it up. Without this the
        // EditText keeps focus after the keyboard is hidden and the next tap brings it
        // straight back.
        root.Focusable = true;
        root.FocusableInTouchMode = true;
        root.Clickable = true;

        // A focusable view with a non-stateful background gets the framework's default
        // focus highlight drawn over the whole of it. On a full-screen root that is a
        // sheet of colour over the entire app, so it is turned off here as well as being
        // made translucent in the theme.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            root.DefaultFocusHighlightEnabled = false;
        }

        root.Click += (_, _) => DismissKeyboard();
        _root = root;

        // Remembered in order so typing mode can fold exactly this band away.
        _contextViews.Clear();
        _contextViews.Add(BuildHeader(padding));
        _contextViews.Add(NeonTheme.Rule(this, NeonTheme.Magenta));
        _contextViews.Add(BuildStatusStrip(padding));
        _contextViews.Add(BuildTargetRow(padding));

        foreach (var view in _contextViews)
        {
            root.AddView(view);
        }

        // The conversation takes whatever is left, and shrinks rather than pushing the
        // controls off the bottom when the keyboard opens.
        root.AddView(BuildTranscript(padding));

        root.AddView(NeonTheme.Rule(this, NeonTheme.Cyan));
        root.AddView(BuildComposer(padding));
        root.AddView(BuildAutoSendRow(padding));
        root.AddView(BuildControlRow(padding));

        AutomatonDebug.LogInfo("ChatDirectorActivity.BuildLayout: Exit");
        return root;
    }

    private View BuildHeader(int padding)
    {
        var row = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal
        };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, 0, 0, padding / 2);

        var titles = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };

        var title = NeonTheme.Heading(this, "Automaton", NeonTheme.Magenta, 20f);
        titles.AddView(title);

        var subtitle = NeonTheme.Heading(this, "Director", NeonTheme.Cyan, 12f);
        titles.AddView(subtitle);

        row.AddView(titles);

        // Chat mode (XADVPS.md §2): talk straight to one chat instead of the Director. Remembered.
        var chatButton = NeonTheme.StylePill(this, new Button(this) { Text = "Chat" }, NeonTheme.Magenta, 12f);
        chatButton.Click += (_, _) => SwitchToChat();
        row.AddView(chatButton);

        // The VPS on the Director's host, live (XADVPS.md §3).
        var vpsButton = NeonTheme.StylePill(this, new Button(this) { Text = "VPS" }, NeonTheme.Cyan, 12f);
        vpsButton.Click += (_, _) => StartActivity(new Intent(this, typeof(ComputerActivity)));
        row.AddView(vpsButton);

        var settingsButton = NeonTheme.StylePill(this, new Button(this) { Text = "Setup" }, NeonTheme.Violet, 12f);
        settingsButton.Click += (_, _) => StartActivity(new Intent(this, typeof(SettingsActivity)));
        row.AddView(settingsButton);

        return row;
    }

    private void SwitchToChat()
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.SwitchToChat");
        DirectorApp.Settings(this).ChatMode = true;
        StartActivity(new Intent(this, typeof(ChatActivity)));
    }

    private View BuildStatusStrip(int padding)
    {
        var strip = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal
        };
        strip.SetGravity(GravityFlags.CenterVertical);
        strip.Background = NeonTheme.PanelBox(this, NeonTheme.Dim, 8f);
        strip.SetPadding(padding / 2, padding / 2, padding / 2, padding / 2);

        var lampSize = NeonTheme.Dip(this, 10f);
        _statusLamp = new View(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(lampSize, lampSize)
        };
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

    private View BuildTargetRow(int padding)
    {
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(0, padding / 2, 0, 0);

        column.AddView(NeonTheme.Label(this, "Talking to"));

        _targetAdapter = new NeonSpinnerAdapter(this);
        _targetAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);

        _targetSpinner = new Spinner(this)
        {
            Adapter = _targetAdapter,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
        };
        _targetSpinner.Background = NeonTheme.PanelBox(this, NeonTheme.Cyan, 8f);
        _targetSpinner.SetPadding(padding / 2, padding / 3, padding / 2, padding / 3);
        _targetSpinner.ItemSelected += OnTargetSelected;
        column.AddView(_targetSpinner);

        return column;
    }

    private View BuildTranscript(int padding)
    {
        var column = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                0,
                1f)
        };
        column.SetPadding(0, padding, 0, padding / 2);

        column.AddView(NeonTheme.Label(this, "Conversation"));

        _transcriptAdapter = new TranscriptAdapter(this);
        _transcriptList = new ListView(this)
        {
            Adapter = _transcriptAdapter,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                0,
                1f)
        };

        // The stock divider is a light hairline, which on this background reads as a
        // scratch across the screen. Rows carry their own spacing instead.
        _transcriptList.DividerHeight = 0;
        _transcriptList.Divider = null;
        _transcriptList.Selector = new Android.Graphics.Drawables.ColorDrawable(Color.Transparent);
        _transcriptList.CacheColorHint = Color.Transparent;
        _transcriptList.SetPadding(0, NeonTheme.Dip(this, 4f), 0, 0);
        _transcriptList.TranscriptMode = TranscriptMode.Normal;

        // Reaching for the conversation means you have finished typing. Not handled, so
        // the list still scrolls normally.
        _transcriptList.Touch += (_, e) =>
        {
            if (e.Event?.Action == MotionEventActions.Down)
            {
                DismissKeyboard();
            }

            e.Handled = false;
        };
        column.AddView(_transcriptList);

        return column;
    }

    private View BuildComposer(int padding)
    {
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(0, padding / 2, 0, 0);

        // The composed message. Editable by hand on purpose: dictation is rarely
        // perfect, and fixing one word should not mean saying the whole thing again.
        _composer = new EditText(this)
        {
            Hint = "Dictate or type…",
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
        };
        _composer.SetSingleLine(false);
        _composer.InputType = Android.Text.InputTypes.ClassText
            | Android.Text.InputTypes.TextFlagMultiLine
            | Android.Text.InputTypes.TextFlagCapSentences;

        // Grows with what is in it, between two and five lines. A fixed box wastes a
        // third of a small phone's screen while empty and still cannot show a long
        // dictated paragraph; the conversation above gets the space instead.
        _composer.SetMinLines(2);
        _composer.SetMaxLines(5);

        // A multi-line field normally offers a return key and no way out, which left the
        // keyboard covering half the screen with nothing to dismiss it.
        //
        // The raw input type is set without the multi-line flag so the IME offers Done
        // instead of a newline; the box still wraps and still shows several lines,
        // because that comes from the line counts above rather than from the input type.
        // Text set in code - a dictated phrase with line breaks in it - is unaffected.
        _composer.ImeOptions = Android.Views.InputMethods.ImeAction.Done;
        _composer.SetRawInputType(Android.Text.InputTypes.ClassText
            | Android.Text.InputTypes.TextFlagCapSentences);
        _composer.SetHorizontallyScrolling(false);
        _composer.EditorAction += OnComposerEditorAction;

        // Typing mode is driven by KeyboardWatcher rather than from here: whether the
        // keyboard is actually on screen is the thing that matters, and focus is only
        // loosely related to it.
        NeonTheme.StyleField(this, _composer, NeonTheme.Magenta);

        // Every edit - typed or dictated - restarts the silence the auto-send is waiting
        // for. This is the only place the countdown is armed from.
        _composer.TextChanged += (_, _) => TouchAutoSend();
        column.AddView(_composer);

        _dictationHint = new TextView(this)
        {
            TextSize = 11f,
            Text = string.Empty
        };
        _dictationHint.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        _dictationHint.SetTextColor(NeonTheme.Amber);
        _dictationHint.SetPadding(NeonTheme.Dip(this, 2f), padding / 3, 0, 0);
        column.AddView(_dictationHint);

        return column;
    }

    private View BuildAutoSendRow(int padding)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, padding / 2, 0, 0);

        // Live voice (LIVEVOICE.md §10i): talk hands-free and talk over the Director.
        _liveButton = NeonTheme.StylePill(this, new Button(this) { Text = "Live" }, NeonTheme.Lime, 11f);
        _liveButton.Click += OnLiveToggled;
        row.AddView(_liveButton);

        _autoSendButton = NeonTheme.StylePill(this, new Button(this) { Text = "Auto" }, NeonTheme.Amber, 11f);
        _autoSendButton.Click += OnAutoSendToggled;
        _autoSendButton.LongClick += (_, _) => StartActivity(new Intent(this, typeof(SettingsActivity)));
        row.AddView(_autoSendButton);

        _autoSendStatus = new TextView(this)
        {
            TextSize = 11f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _autoSendStatus.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        _autoSendStatus.SetTextColor(NeonTheme.Dim);
        _autoSendStatus.SetPadding(padding / 2, 0, 0, 0);
        row.AddView(_autoSendStatus);

        return row;
    }

    private View BuildControlRow(int padding)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, padding / 2, 0, 0);

        _clearButton = NeonTheme.StylePill(this, new Button(this) { Text = "Clear" }, NeonTheme.Violet, 12f);
        _clearButton.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        _clearButton.Click += OnClearClicked;
        row.AddView(_clearButton);

        // Sized by the button itself rather than pinned here, so it can give ground when
        // the keyboard opens instead of pushing the row off the bottom of the screen.
        _talkButton = new NeonTalkButton(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent,
                ViewGroup.LayoutParams.WrapContent)
        };
        _talkButton.Touch += OnTalkButtonTouch;
        row.AddView(_talkButton);

        _sendButton = NeonTheme.StylePill(this, new Button(this) { Text = "Send" }, NeonTheme.Cyan, 12f);
        _sendButton.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        _sendButton.Click += OnSendClicked;
        row.AddView(_sendButton);

        return row;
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
                if (_live?.IsOn == true)
                {
                    // Holding the talk button is a clear wish to go back to push-to-talk.
                    _live.Stop("You pressed the talk button.");
                    break;
                }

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

    private void BeginRecording(bool automaticEndpoint = false)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.BeginRecording: Entry");

        if (_audio == null || _isRecording)
        {
            AutomatonDebug.LogWarning("ChatDirectorActivity.BeginRecording: Exit - already recording or no audio");
            return;
        }

        _wakeActivation?.Stop();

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

        // Reaching for the microphone is the end of typing, whatever else happens next.
        DismissKeyboard();

        // The reply is not worth hearing over your own next sentence.
        _audio.StopPlayback();

        var endpointOptions = automaticEndpoint ? new VoiceUtteranceEndpointOptions() : null;
        Action<VoiceUtteranceEndReason>? endpoint = automaticEndpoint ? OnAutomaticCaptureEndpoint : null;
        if (!_audio.StartCapture(endpointOptions, endpoint))
        {
            Toast.MakeText(this, "Could not open the microphone.", ToastLength.Short)?.Show();
            AutomatonDebug.LogError("ChatDirectorActivity.BeginRecording: Exit - capture refused");
            _wakeTriggeredCapture = false;
            _sendWakeTranscript = false;
            StartWakeActivationIfEligible();
            return;
        }

        _isRecording = true;
        _recordingStartedUtc = DateTime.UtcNow;

        if (_talkButton != null)
        {
            _talkButton.Recording = true;
            _talkButton.Ripple();
        }

        // Talking is the clearest possible statement that the message is not finished.
        CancelAutoSend();

        AutomatonDebug.LogInfo("ChatDirectorActivity.BeginRecording: Exit - recording");
    }

    private void OnAutomaticCaptureEndpoint(VoiceUtteranceEndReason reason)
    {
        RunOnUiThread(() =>
        {
            if (!_isRecording || !_wakeTriggeredCapture)
            {
                return;
            }

            var noSpeech = reason == VoiceUtteranceEndReason.NoSpeech;
            if (noSpeech)
            {
                _sendWakeTranscript = false;
                SetDictationHint("No request heard. Say “Hello Tal” to try again.");
            }

            EndRecording(cancelled: noSpeech);
        });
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
            _talkButton.Recording = false;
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
                RunOnUiThread(() =>
                {
                    _wakeTriggeredCapture = false;
                    _sendWakeTranscript = false;
                    TouchAutoSend();
                    StartWakeActivationIfEligible();
                });
                return;
            }

            if (wav == null)
            {
                RunOnUiThread(() =>
                {
                    SetDictationHint("That was too short to hear.");
                    _wakeTriggeredCapture = false;
                    _sendWakeTranscript = false;
                    TouchAutoSend();
                    StartWakeActivationIfEligible();
                });
                return;
            }

            RunOnUiThread(() => SetDictationHint("Transcribing…"));
            await _session!.DictateAsync(wav, durationMs);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatDirectorActivity.FinishRecordingAsync: {ex.Message}");
            RunOnUiThread(() =>
            {
                SetDictationHint("Could not send that recording.");
                _wakeTriggeredCapture = false;
                _sendWakeTranscript = false;
                TouchAutoSend();
                StartWakeActivationIfEligible();
            });
        }
    }

    /// <summary>
    /// Asked for so the foreground service's notification is visible. The service runs
    /// whether or not this is granted, so a refusal costs the user only the indicator.
    /// </summary>
    private void AskForNotificationPermission()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu)
        {
            return;
        }

        if (CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted)
        {
            return;
        }

        AutomatonDebug.LogInfo("ChatDirectorActivity.AskForNotificationPermission: requesting");
        RequestPermissions([Manifest.Permission.PostNotifications], PostNotificationsRequestCode);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;

        if (requestCode == PostNotificationsRequestCode)
        {
            AutomatonDebug.LogInfo($"ChatDirectorActivity.OnRequestPermissionsResult: notifications granted={granted}");
            return;
        }

        if (requestCode != RecordAudioRequestCode)
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatDirectorActivity.OnRequestPermissionsResult: microphone granted={granted}");

        _recordAudioPermissionRequested = false;

        SetDictationHint(granted
            ? "Microphone ready. Hold the button to talk."
            : "Dictation needs microphone permission.");

        if (granted)
        {
            StartWakeActivationIfEligible();
        }
    }

    private void OnSendClicked(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnSendClicked: Entry");
        Send("the Send button");
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnSendClicked: Exit");
    }

    /// <summary>
    /// Sends whatever is composed. The one path out of this screen, whether the press
    /// came from a finger or from the auto-send timer.
    /// </summary>
    private void Send(string trigger)
    {
        AutomatonDebug.LogInfo($"ChatDirectorActivity.Send: Entry - trigger={trigger}");

        CancelAutoSend();

        var text = _composer?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("ChatDirectorActivity.Send: Exit - nothing composed");
            return;
        }

        if (_session?.IsAttached != true)
        {
            Toast.MakeText(this, "Not connected to a Director.", ToastLength.Short)?.Show();
            AutomatonDebug.LogWarning("ChatDirectorActivity.Send: Exit - not attached");
            return;
        }

        // Cleared immediately: the message is gone from here either way, and leaving it
        // behind invites sending the same thing twice.
        _composer!.Text = string.Empty;
        DismissKeyboard();
        AppendTranscript("You", text, NeonTheme.Magenta);

        _ = _session.SendAsync(text);

        AutomatonDebug.LogInfo($"ChatDirectorActivity.Send: Exit - sent {text.Length} chars");
    }

    private void OnClearClicked(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnClearClicked: Entry");

        // Local only. Nothing was ever sent, so there is nothing to tell the host.
        CancelAutoSend();

        if (_composer != null)
        {
            _composer.Text = string.Empty;
        }

        DismissKeyboard();
        SetDictationHint(string.Empty);
        AutomatonDebug.LogInfo("ChatDirectorActivity.OnClearClicked: Exit");
    }

    private void OnAutoSendToggled(object? sender, EventArgs e)
    {
        var settings = DirectorApp.Settings(this);
        settings.AutoSendEnabled = !settings.AutoSendEnabled;

        AutomatonDebug.LogInfo($"ChatDirectorActivity.OnAutoSendToggled: now {settings.AutoSendEnabled}");

        RenderAutoSendButton();
        TouchAutoSend();

        Toast.MakeText(
            this,
            settings.AutoSendEnabled
                ? $"Auto-send on. A pause of {FormatSeconds(settings.AutoSendPauseMs)} sends the message."
                : "Auto-send off.",
            ToastLength.Short)?.Show();
    }

    /// <summary>
    /// Restarts the silence the auto-send is waiting for.
    ///
    /// Called from everything that means "the user is not finished": a keystroke, a
    /// dictated phrase landing, a recording starting. Every one of the reasons not to
    /// arm the timer is checked here rather than at the call sites, so there is one
    /// description of when a message is allowed to send itself.
    /// </summary>
    private void TouchAutoSend()
    {
        CancelAutoSend();

        var settings = DirectorApp.Settings(this);
        if (!settings.AutoSendEnabled)
        {
            RenderAutoSendButton();
            return;
        }

        if (_isRecording)
        {
            SetAutoSendStatus("Listening…");
            return;
        }

        // Words still on their way back would land in the box after it had been sent, so
        // the next message would open with the tail of this one.
        if (_session?.PendingDictationCount > 0)
        {
            SetAutoSendStatus("Waiting for the transcript…");
            return;
        }

        if (string.IsNullOrWhiteSpace(_composer?.Text))
        {
            SetAutoSendStatus($"Armed · pause {FormatSeconds(settings.AutoSendPauseMs)}");
            return;
        }

        if (_session?.IsAttached != true)
        {
            SetAutoSendStatus("Not attached — will not send.");
            return;
        }

        _autoSendDeadline = SystemClock.ElapsedRealtime() + settings.AutoSendPauseMs;
        _handler.PostDelayed(_autoSendTick!, AutoSendTickMs);

        AutomatonDebug.Log($"ChatDirectorActivity.TouchAutoSend: armed for {settings.AutoSendPauseMs}ms");
    }

    private void CancelAutoSend()
    {
        if (_autoSendDeadline == 0)
        {
            return;
        }

        AutomatonDebug.Log("ChatDirectorActivity.CancelAutoSend: countdown cleared");
        _autoSendDeadline = 0;

        if (_autoSendTick != null)
        {
            _handler.RemoveCallbacks(_autoSendTick);
        }
    }

    private void OnAutoSendTick()
    {
        if (_autoSendDeadline == 0)
        {
            return;
        }

        var remaining = _autoSendDeadline - SystemClock.ElapsedRealtime();
        if (remaining <= 0)
        {
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnAutoSendTick: the pause elapsed, sending");
            _autoSendDeadline = 0;
            Send("the auto-send pause");
            TouchAutoSend();
            return;
        }

        SetAutoSendStatus($"Sending in {FormatSeconds((int)remaining)}…");
        _handler.PostDelayed(_autoSendTick!, AutoSendTickMs);
    }

    private void RenderAutoSendButton()
    {
        if (_autoSendButton == null)
        {
            return;
        }

        var settings = DirectorApp.Settings(this);
        var accent = settings.AutoSendEnabled ? NeonTheme.Lime : NeonTheme.Dim;

        _autoSendButton.Text = settings.AutoSendEnabled ? "Auto ▸ on" : "Auto ▸ off";
        _autoSendButton.Background = NeonTheme.PillButton(this, accent);
        _autoSendButton.SetTextColor(accent);

        SetAutoSendStatus(settings.AutoSendEnabled
            ? $"Armed · pause {FormatSeconds(settings.AutoSendPauseMs)}"
            : "Hold to talk, then press Send.");
    }

    private void SetAutoSendStatus(string text)
    {
        if (_autoSendStatus == null)
        {
            return;
        }

        // While live voice runs, this line is its status (RenderLive).
        if (_live?.IsOn == true)
        {
            return;
        }

        _autoSendStatus.Text = text ?? string.Empty;
    }

    private static string FormatSeconds(int milliseconds)
    {
        return $"{milliseconds / 1000.0:0.0}s";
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
        AppendTranscript("Link", $"Talking to {chosen.DeviceName}", NeonTheme.Dim);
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

            // The edit above already restarted the countdown through TextChanged; this
            // makes the intent explicit rather than relying on that side effect.
            TouchAutoSend();

            if (_sendWakeTranscript)
            {
                _sendWakeTranscript = false;
                _wakeTriggeredCapture = false;
                Send("the Hello Tal wake phrase");
            }

            StartWakeActivationIfEligible();
        });
    }

    private void OnDictationFailed(string reason)
    {
        RunOnUiThread(() =>
        {
            _wakeTriggeredCapture = false;
            _sendWakeTranscript = false;
            SetDictationHint(reason);
            TouchAutoSend();
            StartWakeActivationIfEligible();
        });
    }

    private void OnDictationPendingChanged(int pending)
    {
        RunOnUiThread(() =>
        {
            if (pending <= 0)
            {
                // The last transcript landed, so the pause the auto-send is waiting for
                // starts now rather than from whenever the box was last touched.
                TouchAutoSend();
                StartWakeActivationIfEligible();
                return;
            }

            SetDictationHint(pending == 1 ? "Transcribing…" : $"Transcribing {pending} recordings…");
            TouchAutoSend();
        });
    }

    private void OnDirectorSaid(string text)
    {
        RunOnUiThread(() =>
        {
            _wakeActivation?.Stop();
            AppendTranscript("Director", text, NeonTheme.Cyan);
            _ = ResumeWakeAfterPlaybackAsync();
        });
    }

    private async System.Threading.Tasks.Task ResumeWakeAfterPlaybackAsync()
    {
        var generation = Interlocked.Increment(ref _wakeResumeGeneration);
        await System.Threading.Tasks.Task.Delay(150);
        while (_audio?.IsPlaying == true && generation == Volatile.Read(ref _wakeResumeGeneration))
        {
            await System.Threading.Tasks.Task.Delay(100);
        }

        if (generation == Volatile.Read(ref _wakeResumeGeneration))
        {
            RunOnUiThread(() => StartWakeActivationIfEligible());
        }
    }

    private void StartWakeActivationIfEligible(bool requestPermission = false)
    {
        var settings = DirectorApp.Settings(this);
        if (!_isResumed || _wakeActivation == null || !settings.WakeWordEnabled)
        {
            _wakeActivation?.Stop();
            return;
        }

        _wakeActivation.ConfigureWakePhrase(settings.WakePhrase);

        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            if (requestPermission && !_recordAudioPermissionRequested)
            {
                _recordAudioPermissionRequested = true;
                RequestPermissions([Manifest.Permission.RecordAudio], RecordAudioRequestCode);
            }
            return;
        }

        if (_isRecording || _audio?.IsPlaying == true || _session?.PendingDictationCount > 0 || _session?.IsAttached != true)
        {
            return;
        }

        if (_live?.IsOn == true)
        {
            // Live voice holds the microphone and hears everything anyway.
            _wakeActivation.Stop();
            return;
        }

        _wakeActivation.Start();
    }

    private void OnWakePhraseDetected(WakePhraseDetection detection)
    {
        RunOnUiThread(() =>
        {
            if (!_isResumed || _isRecording || _session?.IsAttached != true)
            {
                StartWakeActivationIfEligible();
                return;
            }

            AutomatonDebug.LogInfo($"ChatDirectorActivity.OnWakePhraseDetected: transcript={detection.Transcript}");
            _wakeTriggeredCapture = true;
            _sendWakeTranscript = true;
            SetDictationHint("Hello Tal heard — listening for your request…");
            _talkButton?.Ripple();
            var generation = Interlocked.Increment(ref _wakeResumeGeneration);
            _ = BeginWakeCaptureAfterRecognizerReleaseAsync(generation);
        });
    }

    private async System.Threading.Tasks.Task BeginWakeCaptureAfterRecognizerReleaseAsync(int generation)
    {
        // Android's recognizer and AudioRecord cannot reliably own the microphone at
        // the same instant. Give cancellation a brief handoff window before capture.
        await System.Threading.Tasks.Task.Delay(250);
        RunOnUiThread(() =>
        {
            if (generation != Volatile.Read(ref _wakeResumeGeneration) ||
                !_isResumed ||
                !_wakeTriggeredCapture ||
                _isRecording ||
                _session?.IsAttached != true)
            {
                _wakeTriggeredCapture = false;
                _sendWakeTranscript = false;
                StartWakeActivationIfEligible();
                return;
            }

            BeginRecording(automaticEndpoint: true);
        });
    }

    private void OnWakeActivationStateChanged(VoiceActivationState state, string? detail)
    {
        RunOnUiThread(() =>
        {
            AutomatonDebug.Log($"ChatDirectorActivity.OnWakeActivationStateChanged: {state} - {detail}");
            if (state is VoiceActivationState.Unavailable or VoiceActivationState.Error)
            {
                SetDictationHint(detail ?? "Wake-word listening is unavailable.");
            }
            else if (state == VoiceActivationState.ListeningForWakePhrase &&
                     !_isRecording &&
                     _session?.PendingDictationCount == 0)
            {
                SetDictationHint($"Wake word armed · say “{_wakeActivation?.WakePhrase ?? VoiceActivationDefaults.WakePhrase}”");
            }
        });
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

            AppendTranscript("Worker", text, NeonTheme.Violet);
        });
    }

    private void OnPlaybackProblem(string reason)
    {
        RunOnUiThread(() =>
        {
            AutomatonDebug.LogWarning($"ChatDirectorActivity.OnPlaybackProblem: {reason}");
            SetDictationHint(reason);
        });
    }

    private void OnAttachResult(bool accepted, string message)
    {
        RunOnUiThread(() =>
        {
            AutomatonDebug.LogInfo($"ChatDirectorActivity.OnAttachResult: accepted={accepted}");
            AppendTranscript("Link", message, accepted ? NeonTheme.Lime : NeonTheme.Alarm);

            if (!accepted)
            {
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
                _wakeActivation?.Stop();
            }
            else
            {
                StartWakeActivationIfEligible();
            }

            TouchAutoSend();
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

        _statusText.Text = $"{label.ToUpperInvariant()} · {message}";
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

    /// <summary>
    /// Rearranges the screen for typing.
    ///
    /// The soft keyboard takes a little over half of a phone, and the window is set to
    /// resize rather than pan, so everything that is not needed while typing has to give
    /// way or the bottom of the layout is simply cut off. What survives is the
    /// conversation, the box being typed into, and Clear and Send. The round button goes
    /// because a finger on the keys is not about to hold it, and the header band goes
    /// because it is context rather than control.
    ///
    /// Hidden as Gone rather than Invisible: Invisible would keep reserving the space,
    /// which is the entire problem.
    /// </summary>
    private void SetTypingMode(bool typing)
    {
        AutomatonDebug.Log($"ChatDirectorActivity.SetTypingMode: typing={typing}");

        var wanted = typing ? ViewStates.Gone : ViewStates.Visible;

        if (_talkButton != null && _talkButton.Visibility != wanted)
        {
            _talkButton.Visibility = wanted;
        }

        foreach (var view in _contextViews)
        {
            if (view.Visibility != wanted)
            {
                view.Visibility = wanted;
            }
        }
    }

    private void OnComposerEditorAction(object? sender, TextView.EditorActionEventArgs e)
    {
        if (e?.ActionId != Android.Views.InputMethods.ImeAction.Done)
        {
            if (e != null)
            {
                e.Handled = false;
            }

            return;
        }

        AutomatonDebug.LogInfo("ChatDirectorActivity.OnComposerEditorAction: Done pressed");
        DismissKeyboard();
        e.Handled = true;
    }

    /// <summary>
    /// Puts the soft keyboard away and takes the focus off the composer.
    ///
    /// Both halves are needed: hiding the keyboard while the composer still holds focus
    /// means the very next tap anywhere near it brings the keyboard straight back.
    /// </summary>
    private void DismissKeyboard()
    {
        AutomatonDebug.Log("ChatDirectorActivity.DismissKeyboard: Entry");

        var focused = CurrentFocus ?? _composer;
        if (focused?.WindowToken == null)
        {
            AutomatonDebug.Log("ChatDirectorActivity.DismissKeyboard: Exit - nothing focused");
            return;
        }

        try
        {
            if (GetSystemService(InputMethodService) is Android.Views.InputMethods.InputMethodManager manager)
            {
                manager.HideSoftInputFromWindow(focused.WindowToken, Android.Views.InputMethods.HideSoftInputFlags.None);
            }
            else
            {
                AutomatonDebug.LogError("ChatDirectorActivity.DismissKeyboard: no input method manager");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatDirectorActivity.DismissKeyboard: {ex.Message}");
        }

        _composer?.ClearFocus();
        _root?.RequestFocus();

        AutomatonDebug.Log("ChatDirectorActivity.DismissKeyboard: Exit");
    }

    private void SetDictationHint(string text)
    {
        if (_dictationHint == null)
        {
            return;
        }

        _dictationHint.Text = text ?? string.Empty;
    }

    private void SubscribeLive()
    {
        if (_live == null)
        {
            return;
        }

        _live.Changed += OnLiveChanged;
        _live.StatusChanged += OnLiveStatus;
        _live.Heard += OnLiveHeard;
    }

    private void UnsubscribeLive()
    {
        if (_live == null)
        {
            return;
        }

        _live.Changed -= OnLiveChanged;
        _live.StatusChanged -= OnLiveStatus;
        _live.Heard -= OnLiveHeard;
    }

    private void OnLiveToggled(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo($"ChatDirectorActivity.OnLiveToggled: on={_live?.IsOn}");
        if (_live == null || _session == null)
        {
            return;
        }

        if (_live.IsOn)
        {
            _live.Stop("You switched live voice off.");
            return;
        }

        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            AutomatonDebug.LogInfo("ChatDirectorActivity.OnLiveToggled: requesting microphone permission");
            RequestPermissions([Manifest.Permission.RecordAudio], RecordAudioRequestCode);
            return;
        }

        if (_session.IsAttached != true)
        {
            Toast.MakeText(this, "Not connected to a Director yet.", ToastLength.Short)?.Show();
            return;
        }

        // Live voice takes the microphone and the speaker from push-to-talk and the wake word.
        if (_isRecording)
        {
            EndRecording(cancelled: true);
        }

        _wakeActivation?.Stop();
        _audio?.StopPlayback();
        CancelAutoSend();
        DismissKeyboard();
        _liveLine = "Starting live voice…";
        RenderLive();
        _ = _live.StartAsync(_session);
    }

    private void OnLiveChanged(bool on, string message)
    {
        RunOnUiThread(() =>
        {
            AppendTranscript("Live", on ? "Live voice on - just talk, and talk over the Director to interrupt." : message, on ? NeonTheme.Lime : NeonTheme.Dim);
            _liveLine = on ? "Listening" : string.Empty;
            RenderLive();
            if (!on)
            {
                RenderAutoSendButton();
                StartWakeActivationIfEligible();
            }
        });
    }

    private void OnLiveStatus(string state, string line)
    {
        RunOnUiThread(() =>
        {
            _liveLine = line;
            RenderLive();
        });
    }

    private void OnLiveHeard(string text)
    {
        RunOnUiThread(() => AppendTranscript("You", text, NeonTheme.Magenta));
    }

    /// <summary>The Live button lit while on; the status beside it says what live voice is doing.</summary>
    private void RenderLive()
    {
        var on = _live?.IsOn == true;
        if (_liveButton != null)
        {
            _liveButton.Text = on ? "Live ●" : "Live";
            _liveButton.Alpha = on ? 1f : 0.75f;
        }

        if (_talkButton != null)
        {
            _talkButton.Alpha = on ? 0.4f : 1f;
        }

        if (on && _autoSendStatus != null)
        {
            _autoSendStatus.Text = _liveLine;
        }
    }

    private void AppendTranscript(string who, string text, Color accent)
    {
        if (_transcriptAdapter == null || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _transcriptAdapter.Add(new TranscriptEntry
        {
            Who = who,
            Text = text,
            Accent = accent
        });

        _transcriptCount++;

        // A phone left running for a day should not grow an unbounded list.
        if (_transcriptCount > TranscriptLimit)
        {
            _transcriptAdapter.TrimTo(TranscriptLimit);
            _transcriptCount = TranscriptLimit;
        }

        _transcriptAdapter.NotifyDataSetChanged();
        _transcriptList?.SmoothScrollToPosition(_transcriptCount - 1);
    }

    /// <summary>
    /// A handler callback that can be removed again.
    ///
    /// <c>Handler.PostDelayed(Action, long)</c> wraps the delegate in a fresh Java object
    /// each call, so the matching <c>RemoveCallbacks</c> has nothing to match and the
    /// countdown could never be cancelled. Holding one runnable and posting that fixes it.
    /// </summary>
    private sealed class RunnableAction : Java.Lang.Object, Java.Lang.IRunnable
    {
        private readonly Action _action;

        public RunnableAction(Action action)
        {
            _action = action ?? throw new ArgumentNullException(nameof(action));
        }

        public void Run()
        {
            _action();
        }
    }

    /// <summary>
    /// The device picker, in the app's colours.
    ///
    /// The stock spinner rows take their colour from the framework's own layouts, which
    /// on this theme come out as dark text on a dark sheet.
    /// </summary>
    private sealed class NeonSpinnerAdapter : ArrayAdapter<string>
    {
        private readonly Context _context;

        public NeonSpinnerAdapter(Context context)
            : base(context, Android.Resource.Layout.SimpleSpinnerItem, new List<string>())
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public override View GetView(int position, View? convertView, ViewGroup parent)
        {
            var view = base.GetView(position, convertView, parent);
            Paint(view, NeonTheme.Ink, dropDown: false);
            return view;
        }

        public override View GetDropDownView(int position, View? convertView, ViewGroup? parent)
        {
            var view = base.GetDropDownView(position, convertView, parent);
            Paint(view, NeonTheme.Cyan, dropDown: true);
            return view;
        }

        private void Paint(View? view, Color colour, bool dropDown)
        {
            if (view is not TextView text)
            {
                return;
            }

            text.SetTextColor(colour);
            text.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
            text.TextSize = 14f;

            if (!dropDown)
            {
                return;
            }

            text.SetBackgroundColor(NeonTheme.Panel);
            text.SetPadding(
                NeonTheme.Dip(_context, 14f),
                NeonTheme.Dip(_context, 12f),
                NeonTheme.Dip(_context, 14f),
                NeonTheme.Dip(_context, 12f));
        }
    }
}
