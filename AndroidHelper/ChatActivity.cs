using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using AndroidHelper.Presentation;

namespace AndroidHelper;

/// <summary>
/// The Chat screen (XADVPS.md §0f), where the app opens: one chat on an Automaton device - its recent
/// messages, the reply streaming in as it is written, what the agent is doing ("Running cu_click…"),
/// Stop, its prompts as dialogs, and its verbosity. Voice is Live only: a barge-in conversation with
/// the chat, or - with the Director toggle on, as in the desktop composer - with the chat's own
/// Director, which typed messages then go to as well. A typed message's reply is not spoken.
/// One of the screens swiped between (PageNavigator): Settings | Inbox | Chat | VPS.
/// </summary>
[Activity(
    Label = "Automaton",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
public class ChatActivity : Activity
{
    private const int PaddingDip = 12;
    private const int MessagesShown = 40;
    private const int RecordAudioRequestCode = 4101;
    private const int PostNotificationsRequestCode = 4102;
    private const int CameraRequestCode = 4103;
    private const int FilesRequestCode = 4104;
    private const string CameraPathKey = "camera_path";
    private static readonly string[] Verbosities = { DirectorChatVerbosity.Terse, DirectorChatVerbosity.Normal, DirectorChatVerbosity.Verbose };

    private DirectorChatClient? _chat;
    private DirectorSettings? _settings;
    private TextView? _title;
    private TextView? _subtitle;
    private TextView? _status;
    private Spinner? _verbosity;
    private TranscriptAdapter? _transcript;
    private ListView? _transcriptList;
    private EditText? _composer;
    private Button? _sendButton;
    private Button? _stopButton;
    private string _loadedKey = string.Empty;
    private bool _loadWaiting;
    private string? _turnId;
    private string _deviceName = string.Empty;
    // The verbosity the drop-down shows. A selection equal to it is the screen's own (Spinner
    // reports SetSelection later, after any flag around it is down), not the person's.
    private string _shownVerbosity = DirectorChatVerbosity.Normal;

    // Chosen here and sent, but not yet read back from the device: a reload in between keeps it.
    private string? _pendingVerbosity;

    // Tools and Think: whether tool calls and the model's thinking show as bubbles (off by default).
    private CheckBox? _showTools;
    private CheckBox? _showThinking;

    // The chat as last drawn, redrawn when Tools or Think changes.
    private ChatTranscript? _lastTranscript;

    // Streaming groups identify their own rows, even when unrelated notices are appended.
    private string _replyGroup = string.Empty;
    private string _directorGroup = string.Empty;
    private readonly TranscriptLoadGate _loads = new();
    private int _historyLimit = MessagesShown;
    private Button? _earlier;
    private int _notifiedCount;
    private EventHandler? _tailLayout;
    private bool _touchingTranscript;

    // A streamed reply arrives a few characters at a time, dozens of times a second. Each piece only
    // records the text so far; the bubbles are redrawn at most ten times a second (ReplyRedrawMs).
    // Redrawn on every piece, a long reply hung the screen.
    private const int ReplyRedrawMs = 100;
    private readonly Handler _ui = new(Looper.MainLooper!);
    private readonly object _replyGate = new();
    private string? _replyTurn;
    private string? _replyText;
    private bool _replyQueued;

    // The Chats screen opens by itself once, when there is no chat yet; after that, Back must leave it
    // closed (it opened again on every return, so it could not be swiped away).
    private bool _offeredChats;

    // ---- Live and the Director (XADVPS.md §0f) ----
    private DirectorSession? _session;
    private DirectorLiveController? _live;
    private Button? _directorButton;
    private Button? _liveButton;
    private bool _isResumed;
    private bool _askedNotifications;
    private string _liveLine = string.Empty;

    // A typed message went to the Director; its answer replaces the placeholder.
    private bool _awaitingDirector;

    // Photos and files waiting to go with the next message, prepared as the desktop prepares them;
    // shown as chips above the composer. The camera's photo is written to a file of the app's own.
    private readonly List<ChatAttachment> _pending = new();
    private LinearLayout? _chips;
    private HorizontalScrollView? _chipsScroll;
    private string? _cameraPath;
    private int _preparing;

    // The busy bar, and what keeps it lit: a load, a turn at the desk, live voice thinking.
    private ProgressBar? _busy;
    private bool _loading;
    private bool _deskBusy;
    private bool _liveThinking;

    // A turn sent from here is running: set the moment Send is pressed, before the turn has an id
    // (keyed on the id, the bar never lit - the check ran before the id arrived).
    private bool _turnRunning;

    // Swiping between the screens, and the pull down on the header that opens the chat list.
    private PageNavigator? _pages;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ChatActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);
        _settings = DirectorApp.Settings(this);
        InboxNotifications.HandleOpen(this, Intent);
        _cameraPath = savedInstanceState?.GetString(CameraPathKey);
        SetContentView(BuildLayout());
        _pages = new PageNavigator(
            this,
            DirectorPage.Chat,
            blocksSwipeAt: e => PageNavigator.IsInside(_transcriptList, e),
            pullDownAt: e => PageNavigator.IsAbove(_transcriptList, e),
            pulledDown: OpenChats);
        AutomatonDebug.LogInfo("ChatActivity.OnCreate: Exit");
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        InboxNotifications.HandleOpen(this, intent);
        if (_isResumed && _chat != null)
        {
            RenderHeader();
            _ = LoadAsync();
        }
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ChatActivity.OnResume: Entry");
        base.OnResume();
        _chat = DirectorApp.Chat(this);
        _chat.ReplyText += OnReplyText;
        _chat.Activity += OnActivity;
        _chat.PromptAsked += OnPromptAsked;
        _chat.TurnFinished += OnTurnFinished;
        _chat.DevicesChanged += OnDevicesChanged;
        _pages?.Reset();
        EnsureConnection();
        _ = DirectorApp.Inbox(this).RequestAsync();
        ResumeVoice();

        if (_settings != null && IsNewChat)
        {
            // New chat (XADVPS.md §2.2): a device but no chat yet; the first message makes it.
            RenderHeader();
            var newKey = $"{_settings.ChatDeviceId}/";
            if (newKey != _loadedKey)
            {
                _loadedKey = newKey;
                _loadWaiting = false;
                _transcript?.Clear();
                NotifyTranscriptChanged();
            }

            SetStatus("A new chat: its first message makes it, in this phone's own project.");
            AutomatonDebug.LogInfo($"ChatActivity.OnResume: Exit - a new chat on {_settings.ChatDeviceId}");
            return;
        }

        if (_settings == null || string.IsNullOrWhiteSpace(_settings.ChatStateId) || string.IsNullOrWhiteSpace(_settings.ChatDeviceId))
        {
            RenderHeader();
            SetStatus("Pull down on the header to choose a chat.");
            if (!_offeredChats)
            {
                AutomatonDebug.LogInfo("ChatActivity.OnResume: no chat chosen yet; opening the Chats screen once");
                _offeredChats = true;
                OpenChats();
            }

            return;
        }

        RenderHeader();
        RenderVoiceButtons();
        var key = $"{_settings.ChatDeviceId}/{_settings.ChatStateId}";
        if (key != _loadedKey || _turnId == null)
        {
            _ = LoadAsync();
        }

        AutomatonDebug.LogInfo("ChatActivity.OnResume: Exit");
    }

    protected override void OnPause()
    {
        if (_chat != null)
        {
            _chat.ReplyText -= OnReplyText;
            _chat.Activity -= OnActivity;
            _chat.PromptAsked -= OnPromptAsked;
            _chat.TurnFinished -= OnTurnFinished;
            _chat.DevicesChanged -= OnDevicesChanged;
        }

        _loads.Invalidate();
        _touchingTranscript = false;
        CancelTailFollow();
        PauseVoice();
        _pages?.Snapshot();

        // A turn still running carries on at the desk; coming back reloads the chat. Its end is no
        // longer heard here, so Stop goes now - it waited for that end, and stayed lit forever.
        AutomatonDebug.LogInfo($"ChatActivity.OnPause: leaving the screen{(_turnId != null ? $" with turn {_turnId} still running at the desk" : string.Empty)}");
        _turnId = null;
        SetTurnRunning(false);
        base.OnPause();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);

        // The camera app may outlive this screen; the photo's path must come back with it.
        if (_cameraPath != null)
        {
            outState.PutString(CameraPathKey, _cameraPath);
        }
    }

    /// <summary>Back: leaves the app from here, the screen it opens on.</summary>
    public override void OnBackPressed()
    {
        if (_pages?.Back() != true)
        {
            base.OnBackPressed();
        }
    }

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        // Observe touches before selectable text or a horizontal code/table view consumes them.
        if (e?.ActionMasked == MotionEventActions.Down && PageNavigator.IsInside(_transcriptList, e))
        {
            _touchingTranscript = true;
            CancelTailFollow();
        }
        else if (e?.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
            _touchingTranscript = false;
        return _pages != null ? _pages.Dispatch(e, ev => base.DispatchTouchEvent(ev)) : base.DispatchTouchEvent(e);
    }

    /// <summary>The chat list, slid down over this screen (a pull down on the header, or the title).</summary>
    private void OpenChats()
    {
        AutomatonDebug.LogInfo("ChatActivity.OpenChats");
        StartActivity(new Intent(this, typeof(ChatsActivity)));
#pragma warning disable CA1422 // still works; its replacement is not for this
        OverridePendingTransition(Resource.Animation.slide_in_top, 0);
#pragma warning restore CA1422
    }

    // ---- Layout ----

    private View BuildLayout()
    {
        var padding = NeonTheme.Dip(this, PaddingDip);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        // Header: back to the Director, the chat (tap for the Chats screen), the VPS.
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);

        var titles = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Clickable = true,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        titles.SetPadding(padding / 2, 0, padding / 2, 0);
        _title = NeonTheme.Heading(this, "Chat", NeonTheme.Magenta, 16f);
        _title.SetSingleLine(true);
        _title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        titles.AddView(_title);
        _subtitle = NeonTheme.Label(this, "pull down for chats");
        titles.AddView(_subtitle);
        titles.Click += (_, _) => OpenChats();
        header.AddView(titles);

        // The Director and the VPS are a swipe away, and the chat list a pull down on this header.
        root.AddView(PageNavigator.Indicator(this, DirectorPage.Chat));
        root.AddView(header);

        // The chat's verbosity, and what the agent is doing.
        var controls = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        controls.SetGravity(GravityFlags.CenterVertical);
        controls.SetPadding(0, padding / 2, 0, 0);
        _verbosity = new Spinner(this);
        var choices = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, new[] { "Terse", "Normal", "Verbose" });
        choices.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _verbosity.Adapter = choices;
        _verbosity.SetSelection(1);
        _verbosity.Background = NeonTheme.PanelBox(this, NeonTheme.Cyan, 8f);
        _verbosity.ItemSelected += (_, e) => OnVerbosityChosen(e.Position);
        controls.AddView(_verbosity);
        _showTools = ShowBox("Tools", _settings?.ChatShowTools == true, padding);
        _showTools.CheckedChange += (_, e) => OnShowChanged(tools: e.IsChecked, thinking: null);
        controls.AddView(_showTools);
        _showThinking = ShowBox("Think", _settings?.ChatShowThinking == true, padding);
        _showThinking.CheckedChange += (_, e) => OnShowChanged(tools: null, thinking: e.IsChecked);
        controls.AddView(_showThinking);
        root.AddView(controls);

        // What the agent is doing, on a line of its own under the controls.
        _status = NeonTheme.Label(this, string.Empty);
        _status.SetPadding(0, padding / 4, 0, 0);
        root.AddView(_status);

        // Busy: a thin bar that runs while anything is on its way - a load, a reply, the Director, live voice thinking.
        _busy = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Indeterminate = true,
            Visibility = ViewStates.Invisible,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, NeonTheme.Dip(this, 4f))
        };
        _busy.IndeterminateTintList = Android.Content.Res.ColorStateList.ValueOf(NeonTheme.Lime);
        root.AddView(_busy);

        // The conversation.
        _transcript = new TranscriptAdapter(this);
        _transcriptList = new ListView(this)
        {
            Adapter = _transcript,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        };
        _transcriptList.DividerHeight = 0;
        _transcriptList.Divider = null;
        _transcriptList.Selector = new Android.Graphics.Drawables.ColorDrawable(Color.Transparent);
        _transcriptList.CacheColorHint = Color.Transparent;
        _transcriptList.TranscriptMode = TranscriptMode.Disabled;
        _earlier = new Button(this) { Text = "Load earlier messages", Visibility = ViewStates.Gone };
        _earlier.Click += (_, _) =>
        {
            if (_loading || _turnRunning || _historyLimit >= 400) return;
            _historyLimit = Math.Min(400, _historyLimit + MessagesShown);
            _ = LoadAsync();
        };
        root.AddView(_earlier);
        root.AddView(_transcriptList);

        // What waits to go with the next message: a chip each, tapped to take it off.
        _chipsScroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false, Visibility = ViewStates.Gone };
        _chipsScroll.SetPadding(0, padding / 3, 0, 0);
        _chips = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _chipsScroll.AddView(_chips);
        root.AddView(_chipsScroll);

        // Composer.
        var composeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        composeRow.SetGravity(GravityFlags.Bottom);
        composeRow.SetPadding(0, padding / 2, 0, 0);

        var attach = NeonTheme.StylePill(this, new Button(this) { Text = "📎" }, NeonTheme.Cyan, 15f);
        attach.Click += (_, _) => OfferAttach();
        composeRow.AddView(attach);
        _composer = new EditText(this)
        {
            Hint = "Message this chat…",
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _composer.SetMinLines(1);
        _composer.SetMaxLines(5);
        NeonTheme.StyleField(this, _composer, NeonTheme.Cyan);
        composeRow.AddView(_composer);

        _sendButton = NeonTheme.StylePill(this, new Button(this) { Text = "Send" }, NeonTheme.Magenta, 13f);
        _sendButton.Click += (_, _) => _ = SendAsync();
        composeRow.AddView(_sendButton);

        _stopButton = NeonTheme.StylePill(this, new Button(this) { Text = "Stop" }, NeonTheme.Alarm, 13f);
        _stopButton.Click += (_, _) => StopTurn();
        _stopButton.Visibility = ViewStates.Gone;
        composeRow.AddView(_stopButton);
        root.AddView(composeRow);

        // The Director toggle and Live.
        var voiceRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        voiceRow.SetGravity(GravityFlags.CenterVertical);
        voiceRow.SetPadding(0, padding / 2, 0, 0);

        _directorButton = NeonTheme.StylePill(this, new Button(this) { Text = "Director" }, NeonTheme.Violet, 12f);
        _directorButton.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        _directorButton.Click += (_, _) => ToggleDirector();
        voiceRow.AddView(_directorButton);

        _liveButton = NeonTheme.StylePill(this, new Button(this) { Text = "Live" }, NeonTheme.Cyan, 14f);
        _liveButton.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 2f);
        _liveButton.Click += (_, _) => ToggleLive();
        voiceRow.AddView(_liveButton);
        root.AddView(voiceRow);

        RenderVoiceButtons();
        return root;
    }

    // ---- Chat ----

    /// <summary>A tickbox in the app's colours, for the controls row.</summary>
    private CheckBox ShowBox(string text, bool value, int padding)
    {
        var box = new CheckBox(this) { Text = text, Checked = value, TextSize = 13f };
        box.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        box.SetTextColor(NeonTheme.Ink);
        box.ButtonTintList = Android.Content.Res.ColorStateList.ValueOf(NeonTheme.Lime);
        box.SetPadding(0, 0, padding / 2, 0);
        var where = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        where.SetMargins(padding / 2, 0, 0, 0);
        box.LayoutParameters = where;
        return box;
    }

    /// <summary>Tools or Think was ticked or cleared: remembered, and the chat redrawn with or without them.</summary>
    private void OnShowChanged(bool? tools, bool? thinking)
    {
        if (_settings == null)
        {
            return;
        }

        if (tools is bool showTools && showTools != _settings.ChatShowTools)
        {
            _settings.ChatShowTools = showTools;
        }

        if (thinking is bool showThinking && showThinking != _settings.ChatShowThinking)
        {
            _settings.ChatShowThinking = showThinking;
        }

        AutomatonDebug.LogInfo($"ChatActivity.OnShowChanged: tools={_settings.ChatShowTools}, thinking={_settings.ChatShowThinking}");

        // A reply still streaming takes the change with its next words; a finished chat is redrawn now.
        if (_turnId == null && _lastTranscript != null)
        {
            Render(_lastTranscript);
        }
    }

    /// <summary>Puts the drop-down on <paramref name="verbosity"/> without that counting as a choice.</summary>
    private void ShowVerbosity(string verbosity)
    {
        var index = Array.IndexOf(Verbosities, verbosity);
        if (index < 0)
        {
            index = 1;
        }

        _shownVerbosity = Verbosities[index];
        _verbosity?.SetSelection(index);
    }

    /// <summary>
    /// The person picked a verbosity: saved on the chat's device at once (conversation_configure),
    /// so it holds through every reload; a new chat takes it with its first message.
    /// </summary>
    private void OnVerbosityChosen(int position)
    {
        if (position < 0 || position >= Verbosities.Length)
        {
            return;
        }

        var chosen = Verbosities[position];
        if (chosen == _shownVerbosity)
        {
            return;
        }

        _shownVerbosity = chosen;
        _pendingVerbosity = chosen;
        AutomatonDebug.LogInfo($"ChatActivity.OnVerbosityChosen: {chosen}");
        if (_chat == null || _settings == null || IsNewChat || string.IsNullOrWhiteSpace(_settings.ChatStateId))
        {
            AutomatonDebug.LogInfo("ChatActivity.OnVerbosityChosen: no chat yet; it goes with the first message");
            return;
        }

        _ = _chat.ConfigureVerbosityAsync(_settings.ChatDeviceId, _settings.ChatStateId, chosen);
    }

    /// <summary>A device chosen but no chat yet: New chat, made by its first message.</summary>
    private bool IsNewChat =>
        _settings != null &&
        !string.IsNullOrWhiteSpace(_settings.ChatDeviceId) &&
        string.IsNullOrWhiteSpace(_settings.ChatStateId);

    private void RenderHeader()
    {
        if (_settings == null || _title == null || _subtitle == null)
        {
            return;
        }

        var device = _chat?.Devices.FirstOrDefault(d => d.DeviceId == _settings.ChatDeviceId);
        _deviceName = device?.DeviceName ?? (_settings.ChatDeviceId.Length > 0 ? "…" : string.Empty);

        // The chat's name as the device's tree has it: it follows a rename at the desk.
        var named = device?.Tree.Threads.FirstOrDefault(t => string.Equals(t.Id, _settings.ChatStateId, StringComparison.Ordinal))?.Name;
        if (!string.IsNullOrWhiteSpace(named) && named != _settings.ChatName)
        {
            AutomatonDebug.LogInfo($"ChatActivity.RenderHeader: the chat is called '{named}' on {_deviceName}");
            _settings.ChatName = named;
        }

        _title.Text = IsNewChat ? "New chat"
            : string.IsNullOrWhiteSpace(_settings.ChatName) ? "Choose a chat"
            : _settings.ChatName;
        _subtitle.Text = IsNewChat ? $"on {_deviceName} · pull down for chats"
            : string.IsNullOrWhiteSpace(_settings.ChatStateId) ? "tap to choose a chat"
            : $"on {_deviceName} · pull down for chats";
    }

    private void OnDevicesChanged() => RunOnUiThread(() =>
    {
        RenderHeader();

        // A load that failed (the app opened before the connection was up, or it dropped) is tried
        // again as soon as the chat's device shares its chats - that is the sign it is reachable.
        if (!_loadWaiting || _chat == null || _settings == null ||
            !_chat.Devices.Any(d => string.Equals(d.DeviceId, _settings.ChatDeviceId, StringComparison.Ordinal)))
        {
            return;
        }

        AutomatonDebug.LogInfo("ChatActivity.OnDevicesChanged: the chat's device is back; loading again");
        _ = LoadAsync();
    });

    private async Task LoadAsync()
    {
        if (_chat == null || _settings == null)
        {
            return;
        }

        if (_turnRunning) return; // A stale history response must not replace a streaming turn.
        var device = _settings.ChatDeviceId;
        var state = _settings.ChatStateId;
        var key = $"{device}/{state}";
        var firstOpen = _loadedKey != key || _transcript?.Count == 0;
        if (_loadedKey != key)
        {
            _historyLimit = MessagesShown;
            _lastTranscript = null;
            _transcript?.Clear();
            NotifyTranscriptChanged();
        }
        var ticket = _loads.Begin(key);
        // A choice not yet read back belongs to the chat it was made in.
        if (_loadedKey != $"{device}/{state}")
        {
            _pendingVerbosity = null;
        }

        _loadedKey = $"{device}/{state}";
        _loadWaiting = false;
        _loading = true;
        RenderBusy();
        SetStatus("Loading…");
        AutomatonDebug.LogInfo($"ChatActivity.LoadAsync: Entry - {state} on {device}");
        try
        {
            var transcript = await _chat.LoadAsync(device, state, _historyLimit);
            RunOnUiThread(() =>
            {
                if (!_loads.IsCurrent(ticket, $"{_settings?.ChatDeviceId}/{_settings?.ChatStateId}") || _turnRunning) return;
                _loading = false;
                _deskBusy = transcript.IsProcessing;

                // Send or Stop as things stand: only a turn sent from this screen can be stopped here.
                SetTurnRunning(_turnId != null);
                Render(transcript, toBottom: firstOpen);
                SetStatus(transcript.IsProcessing ? (transcript.StatusText ?? "Working at the desk…") : string.Empty);
                RenderBusy();
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.LoadAsync: {ex.Message} - will try again when the device is reachable");
            RunOnUiThread(() =>
            {
                if (!_loads.IsCurrent(ticket, $"{_settings?.ChatDeviceId}/{_settings?.ChatStateId}") || _turnRunning) return;
                _loading = false;
                _loadWaiting = true;
                RenderBusy();
                SetStatus($"Could not load the chat yet ({ex.Message}); trying again when the device is reachable…");
            });
        }
    }

    /// <summary>Redraws the conversation from the device's own record of it.</summary>
    /// <param name="toBottom">
    /// Show the end: a chat just opened or loaded. Otherwise the list keeps its place, following the
    /// end only if it was showing.
    /// </param>
    private void Render(ChatTranscript transcript, bool toBottom = false)
    {
        if (_transcript == null || _settings == null)
        {
            return;
        }

        // The transcript's display name is whatever the last sender called the chat (often its id),
        // so the name comes from the device's tree instead (RenderHeader).
        RenderHeader();

        // The device's own record of the chat's verbosity - unless a choice made here has not
        // reached it yet, which is kept rather than snapped back.
        var stored = (transcript.Verbosity ?? DirectorChatVerbosity.Normal).ToLowerInvariant();
        if (_pendingVerbosity != null && stored == _pendingVerbosity)
        {
            AutomatonDebug.LogInfo($"ChatActivity.Render: the device has the verbosity '{stored}' now");
            _pendingVerbosity = null;
        }

        ShowVerbosity(_pendingVerbosity ?? stored);

        _lastTranscript = transcript;
        _replyGroup = string.Empty;
        var showTools = _settings.ChatShowTools;
        var showThinking = _settings.ChatShowThinking;
        var rendered = new List<TranscriptEntry>();
        if (_earlier != null)
        {
            _earlier.Visibility = transcript.HasMore ? ViewStates.Visible : ViewStates.Gone;
            _earlier.Enabled = _historyLimit < 400;
            _earlier.Text = _historyLimit < 400 ? "Load earlier messages" : "Showing up to 400 messages; full history is on the desk";
        }

        // A tool call's own part stays "pending" for good; how it went is in the "tool" message
        // that answered it, matched by call id.
        var outcomes = transcript.Messages
            .Where(m => m.Role == "tool")
            .SelectMany(m => m.Parts)
            .Where(p => p.Type == "tool" && !string.IsNullOrWhiteSpace(p.CallId) && p.State != null)
            .GroupBy(p => p.CallId!)
            .ToDictionary(g => g.Key, g => g.Last().State!);

        var messageIndex = 0;
        foreach (var message in transcript.Messages)
        {
            var ordinals = new Dictionary<string, int>();
            foreach (var entry in Entries(message, outcomes, transcript.IsProcessing, showTools, showThinking))
            {
                ordinals.TryGetValue(entry.Who, out var ordinal);
                ordinals[entry.Who] = ordinal + 1;
                var messageKey = string.IsNullOrWhiteSpace(message.Id) ? $"legacy:{messageIndex}" : message.Id;
                rendered.Add(entry with { Key = $"{_loadedKey}/{messageKey}/{entry.Who}/{ordinal}" });
            }
            messageIndex++;
        }

        _transcript.ReplaceAll(rendered);
        NotifyTranscriptChanged();
        if (toBottom)
        {
            ScrollToEnd();
        }
    }

    /// <summary>How much of a model's thinking a bubble shows; the rest is on the desk.</summary>
    private const int ThinkingShown = 600;

    /// <summary>
    /// What the phone shows of one message, in the order it happened: the words (magenta), and each
    /// piece of thinking and each tool call as a bubble of its own (white on green). Nothing for tool
    /// plumbing - the pictures computer-use tools send back ride in as user messages.
    /// </summary>
    private static IEnumerable<TranscriptEntry> Entries(ChatTranscriptMessage message, IReadOnlyDictionary<string, ChatToolState> outcomes, bool turnRunning, bool showTools, bool showThinking)
    {
        switch (message.Role)
        {
            case "user":
            {
                var text = string.IsNullOrWhiteSpace(message.Content)
                    ? string.Join("\n", message.Parts.Where(p => p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text)).Select(p => p.Text))
                    : message.Content;

                // Pictures from computer-use tools ride in as user messages; they are not Operator's.
                if (text.StartsWith("[tool output]", StringComparison.Ordinal))
                {
                    yield break;
                }

                var shown = WithAttachments(text.Trim('\r', '\n'), message.Attachments);
                if (string.IsNullOrWhiteSpace(shown))
                {
                    yield break;
                }

                yield return new TranscriptEntry { Who = "You", Text = shown, Accent = NeonTheme.Cyan };
                yield break;
            }

            case "assistant":
            {
                // Thinking written inline in the words is shown only when the message has no
                // thinking parts of its own - otherwise it would be there twice.
                var hasReasoning = message.Parts.Any(p => p.Type == "reasoning" && !string.IsNullOrWhiteSpace(p.Text));
                var inlineThinking = showThinking && !hasReasoning;

                // Words that follow one another are one bubble; thinking and tools break them up.
                var words = new System.Text.StringBuilder();
                var anyWords = false;
                foreach (var part in message.Parts)
                {
                    switch (part.Type)
                    {
                        case "text":
                            if (!string.IsNullOrWhiteSpace(part.Text))
                            {
                                words.Append(words.Length > 0 ? "\n" : string.Empty).Append(part.Text);
                                anyWords = true;
                            }

                            break;

                        case "reasoning":
                            if (!showThinking || string.IsNullOrWhiteSpace(part.Text))
                            {
                                break;
                            }

                            foreach (var entry in Words(words.ToString(), inlineThinking))
                            {
                                yield return entry;
                            }

                            words.Clear();
                            yield return Thinking(part.Text);
                            break;

                        case "tool":
                            if (!showTools || string.IsNullOrWhiteSpace(part.Tool))
                            {
                                break;
                            }

                            foreach (var entry in Words(words.ToString(), inlineThinking))
                            {
                                yield return entry;
                            }

                            words.Clear();
                            yield return ToolCall(part, outcomes, turnRunning);
                            break;
                    }
                }

                foreach (var entry in Words(words.ToString(), inlineThinking))
                {
                    yield return entry;
                }

                // The answer is often only the message's text, beside a thinking part - not a
                // text part of its own.
                if (!anyWords && !string.IsNullOrWhiteSpace(message.Content))
                {
                    foreach (var entry in Words(message.Content, inlineThinking))
                    {
                        yield return entry;
                    }
                }

                yield break;
            }
        }
    }

    /// <summary>
    /// Words as bubbles: any thinking written inline (between &lt;think&gt; tags) as a thinking
    /// bubble when wanted, the rest as the reply. The tags are never shown.
    /// </summary>
    private static IEnumerable<TranscriptEntry> Words(string text, bool showThinking)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var (thinking, answer) = SplitThinking(text);
        if (showThinking && thinking.Length > 0)
        {
            yield return Thinking(thinking);
        }

        if (answer.Length > 0)
        {
            yield return Reply(answer);
        }
    }

    private static (string Thinking, string Answer) SplitThinking(string text) => TranscriptText.SplitThinking(text);

    private static TranscriptEntry Reply(string text) => new() { Who = "Automaton", Text = text.Trim('\r', '\n'), Accent = NeonTheme.Magenta };

    private static TranscriptEntry Thinking(string text)
    {
        var shown = text.Trim();
        if (shown.Length > ThinkingShown)
        {
            shown = shown[..ThinkingShown].TrimEnd() + "…";
        }

        return new TranscriptEntry { Who = "Thinking", Text = shown, Accent = NeonTheme.Lime, Ink = Color.White };
    }

    /// <summary>
    /// A tool call: its name, how it went (from the tool message that answered it, when there is
    /// one), and its title or error. Unanswered, it is running while the turn is, and otherwise
    /// it never got an answer.
    /// </summary>
    private static TranscriptEntry ToolCall(ChatTranscriptPart part, IReadOnlyDictionary<string, ChatToolState> outcomes, bool turnRunning)
    {
        var state = part.State;
        if (!string.IsNullOrWhiteSpace(part.CallId) && outcomes.TryGetValue(part.CallId, out var outcome))
        {
            state = outcome;
        }
        else if (state?.Status is null or "pending" or "running")
        {
            state = new ChatToolState { Status = turnRunning ? "running" : "no result", Title = state?.Title, Error = state?.Error };
        }

        var status = state?.Status;
        var line = string.IsNullOrWhiteSpace(status) || status == "completed" ? part.Tool! : $"{part.Tool} · {status}";
        var detail = !string.IsNullOrWhiteSpace(state?.Error) ? state!.Error : state?.Title;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            line += "\n" + detail.Trim();
        }

        return new TranscriptEntry { Who = status == "error" ? "Tool · failed" : "Tool", Text = line, Accent = NeonTheme.Lime, Ink = Color.White };
    }

    private static TranscriptEntry Note(string text) => new() { Who = "·", Text = text, Accent = NeonTheme.Dim };

    /// <summary>A message's words, with a line naming each attachment under them.</summary>
    private static string WithAttachments(string text, IReadOnlyCollection<ChatAttachment>? attachments)
    {
        if (attachments == null || attachments.Count == 0)
        {
            return text;
        }

        var lines = string.Join("\n", attachments.Select(a => $"📎 {a.FileName}{(string.IsNullOrWhiteSpace(a.Error) ? string.Empty : $" ({a.Error})")}"));
        return string.IsNullOrWhiteSpace(text) ? lines : text + "\n" + lines;
    }

    // ---- Attachments ----

    /// <summary>The paperclip: a photo now, or photos and files from the phone.</summary>
    private void OfferAttach()
    {
        if (DirectorMode)
        {
            Toast.MakeText(this, "The Director takes text only. Turn Director off to send a photo or a file.", ToastLength.Long)?.Show();
            return;
        }

        new AlertDialog.Builder(this)
            .SetTitle("Attach")!
            .SetItems(new[] { "Camera", "Photos and files" }, (_, e) =>
            {
                if (e.Which == 0)
                {
                    TakePhoto();
                }
                else
                {
                    PickFiles();
                }
            })!
            .Show();
    }

    /// <summary>The phone's camera app, writing into this app's cache through the file provider - never the gallery.</summary>
    private void TakePhoto()
    {
        try
        {
            var folder = new Java.IO.File(CacheDir, "camera");
            folder.Mkdirs();
            var file = new Java.IO.File(folder, $"photo-{DateTime.Now:yyyyMMdd-HHmmss}.jpg");
            _cameraPath = file.AbsolutePath;
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(this, PackageName + ".fileprovider", file);
            var intent = new Intent(Android.Provider.MediaStore.ActionImageCapture);
            intent.PutExtra(Android.Provider.MediaStore.ExtraOutput, uri);
            intent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
            AutomatonDebug.LogInfo($"ChatActivity.TakePhoto: the camera writes {_cameraPath}");
            StartActivityForResult(intent, CameraRequestCode);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatActivity.TakePhoto: {ex.GetType().Name}: {ex.Message}");
            _cameraPath = null;
            Toast.MakeText(this, $"Could not open the camera: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    /// <summary>Android's own picker: photos and any other file, several at once.</summary>
    private void PickFiles()
    {
        try
        {
            var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("*/*");
            intent.PutExtra(Intent.ExtraAllowMultiple, true);
            StartActivityForResult(intent, FilesRequestCode);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatActivity.PickFiles: {ex.GetType().Name}: {ex.Message}");
            Toast.MakeText(this, $"Could not open the file picker: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == CameraRequestCode)
        {
            var path = _cameraPath;
            _cameraPath = null;
            AutomatonDebug.LogInfo($"ChatActivity.OnActivityResult: camera {resultCode}, {path}");
            if (resultCode != Result.Ok || path == null || !System.IO.File.Exists(path))
            {
                DeleteQuietly(path);
                return;
            }

            Prepare(System.IO.Path.GetFileName(path), () =>
            {
                try
                {
                    return System.IO.File.ReadAllBytes(path);
                }
                finally
                {
                    DeleteQuietly(path);
                }
            });
            return;
        }

        if (requestCode != FilesRequestCode || resultCode != Result.Ok || data == null)
        {
            return;
        }

        var uris = new List<Android.Net.Uri>();
        if (data.ClipData != null)
        {
            for (var i = 0; i < data.ClipData.ItemCount; i++)
            {
                if (data.ClipData.GetItemAt(i)?.Uri is { } uri)
                {
                    uris.Add(uri);
                }
            }
        }
        else if (data.Data != null)
        {
            uris.Add(data.Data);
        }

        AutomatonDebug.LogInfo($"ChatActivity.OnActivityResult: {uris.Count} file(s) picked");
        foreach (var uri in uris)
        {
            var (name, size) = Describe(uri);
            if (size > AttachmentPreparer.MaxAttachmentBytes)
            {
                Toast.MakeText(this, $"{name} is over the {AttachmentPreparer.MaxAttachmentBytes / (1024 * 1024)} MB limit.", ToastLength.Long)?.Show();
                continue;
            }

            var picked = uri;
            Prepare(name, () =>
            {
                using var input = ContentResolver!.OpenInputStream(picked) ?? throw new System.IO.IOException("The file could not be opened.");
                using var copy = new System.IO.MemoryStream();
                input.CopyTo(copy);
                return copy.ToArray();
            });
        }
    }

    /// <summary>A picked file's name and size, as the picker knows them.</summary>
    private (string Name, long Size) Describe(Android.Net.Uri uri)
    {
        var name = uri.LastPathSegment ?? "file";
        long size = -1;
        try
        {
            using var cursor = ContentResolver?.Query(uri, null, null, null, null);
            if (cursor != null && cursor.MoveToFirst())
            {
                var nameColumn = cursor.GetColumnIndex(Android.Provider.IOpenableColumns.DisplayName);
                var sizeColumn = cursor.GetColumnIndex(Android.Provider.IOpenableColumns.Size);
                if (nameColumn >= 0 && cursor.GetString(nameColumn) is { Length: > 0 } shown)
                {
                    name = shown;
                }

                if (sizeColumn >= 0 && !cursor.IsNull(sizeColumn))
                {
                    size = cursor.GetLong(sizeColumn);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.Describe: {uri}: {ex.Message}");
        }

        return (name, size);
    }

    /// <summary>
    /// Reads and prepares one attachment off the UI thread - a camera photo is megabytes, and
    /// AttachmentPreparer turns it upright and shrinks it - then adds it to the chips.
    /// </summary>
    private void Prepare(string name, Func<byte[]> read)
    {
        Interlocked.Increment(ref _preparing);
        SetStatus($"Getting {name} ready…");
        _ = Task.Run(() =>
        {
            ChatAttachment attachment;
            try
            {
                var bytes = read();
                attachment = AttachmentPreparer.Prepare(name, bytes);
                AutomatonDebug.LogInfo($"ChatActivity.Prepare: '{name}' {bytes.Length / 1024} KB -> {attachment.Kind}, {attachment.MediaType}{(attachment.Error != null ? $", error: {attachment.Error}" : string.Empty)}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ChatActivity.Prepare: '{name}': {ex.GetType().Name}: {ex.Message}");
                RunOnUiThread(() =>
                {
                    Interlocked.Decrement(ref _preparing);
                    SetStatus(string.Empty);
                    Toast.MakeText(this, $"Could not read {name}: {ex.Message}", ToastLength.Long)?.Show();
                });
                return;
            }

            RunOnUiThread(() =>
            {
                Interlocked.Decrement(ref _preparing);
                _pending.Add(attachment);
                RenderChips();
                SetStatus(string.Empty);
            });
        });
    }

    /// <summary>The chips: one per attachment waiting to go, tapped to take it off.</summary>
    private void RenderChips()
    {
        if (_chips == null || _chipsScroll == null)
        {
            return;
        }

        _chips.RemoveAllViews();
        foreach (var attachment in _pending)
        {
            var shown = attachment.FileName.Length > 24 ? attachment.FileName[..21] + "…" : attachment.FileName;
            var chip = NeonTheme.StylePill(this, new Button(this) { Text = $"📎 {shown}  ×" }, attachment.Error == null ? NeonTheme.Cyan : NeonTheme.Alarm, 11f);
            var taken = attachment;
            chip.Click += (_, _) =>
            {
                AutomatonDebug.LogInfo($"ChatActivity.RenderChips: '{taken.FileName}' taken off");
                _pending.Remove(taken);
                RenderChips();
            };
            _chips.AddView(chip);
        }

        _chipsScroll.Visibility = _pending.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    private static void DeleteQuietly(string? path)
    {
        try
        {
            if (path != null && System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.DeleteQuietly: {path}: {ex.Message}");
        }
    }

    private async Task SendAsync()
    {
        if (_chat == null || _settings == null || _composer == null || _transcript == null)
        {
            return;
        }

        var text = _composer.Text?.Trim() ?? string.Empty;
        if ((text.Length == 0 && _pending.Count == 0) || _turnId != null || _awaitingDirector)
        {
            return;
        }

        if (Volatile.Read(ref _preparing) > 0)
        {
            Toast.MakeText(this, "Still getting an attachment ready - a moment.", ToastLength.Short)?.Show();
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.ChatDeviceId))
        {
            OpenChats();
            return;
        }

        if (DirectorMode)
        {
            if (_pending.Count > 0)
            {
                // As at the desk: the Director takes words only.
                Toast.MakeText(this, "The Director takes text only. Turn Director off to send the attachments to the chat.", ToastLength.Long)?.Show();
                return;
            }

            _composer.Text = string.Empty;
            await SendToDirectorAsync(text);
            return;
        }

        var verbosity = Verbosities[Math.Clamp(_verbosity?.SelectedItemPosition ?? 1, 0, 2)];
        var attachments = _pending.ToList();
        _pending.Clear();
        RenderChips();
        _composer.Text = string.Empty;
        _transcript.Add(new TranscriptEntry { Who = "You", Text = WithAttachments(text, attachments), Accent = NeonTheme.Cyan });
        _loads.Invalidate();
        _loading = false;
        // Reconciliation must not shrink an already-open history back to the host's
        // small end-of-turn snapshot. Reserve another history window for the turn.
        _historyLimit = Math.Min(400, _historyLimit + MessagesShown);
        var replyGroup = _replyGroup = Guid.NewGuid().ToString("N");
        _transcript.Add(new TranscriptEntry { Who = "Automaton", Text = "…", Accent = NeonTheme.Magenta, Key = replyGroup + "/Automaton", Group = replyGroup });
        NotifyTranscriptChanged();
        ScrollToEnd();
        SetTurnRunning(true);
        SetStatus("Sending…");

        try
        {
            if (IsNewChat)
            {
                SetStatus("Making the chat…");
                // Named from the words, or from the first attachment when there are none.
                var opening = text.Length > 0 ? text : attachments[0].FileName;
                var created = await _chat.CreateChatAsync(_settings.ChatDeviceId, _settings.DeviceName, opening);
                _settings.ChatStateId = created.ThreadId;
                _settings.ChatName = created.Name;
                _loadedKey = $"{_settings.ChatDeviceId}/{created.ThreadId}";
                AutomatonDebug.LogInfo($"ChatActivity.SendAsync: made '{created.Name}' ({created.ThreadId}) in '{created.ProjectName}'");
                RunOnUiThread(RenderHeader);
            }

            _turnId = await _chat.SendAsync(_settings.ChatDeviceId, _settings.ChatStateId, _settings.ChatName, text, verbosity, attachments);
            AutomatonDebug.LogInfo($"ChatActivity.SendAsync: turn {_turnId} started");
            RunOnUiThread(() => SetStatus("Thinking…"));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.SendAsync: {ex.Message}");
            RunOnUiThread(() =>
            {
                // Not sent: the attachments wait again, rather than being lost with the message.
                _pending.InsertRange(0, attachments);
                RenderChips();
                _transcript.ReplaceGroup(replyGroup, [Note($"Not sent: {ex.Message}") with { Key = replyGroup + "/error", Group = replyGroup }]);
                NotifyTranscriptChanged();
                SetTurnRunning(false);
                SetStatus(string.Empty);
            });
        }
    }

    private void StopTurn()
    {
        if (_chat == null || _turnId == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatActivity.StopTurn: {_turnId}");
        SetStatus("Stopping…");
        _ = _chat.CancelAsync(_turnId);
    }

    /// <summary>More of the reply, from the socket's thread: kept, and drawn on the next tick.</summary>
    private void OnReplyText(string turnId, string text)
    {
        lock (_replyGate)
        {
            _replyTurn = turnId;
            _replyText = text;
            if (_replyQueued)
            {
                return;
            }

            _replyQueued = true;
        }

        _ui.PostDelayed(DrawReply, ReplyRedrawMs);
    }

    /// <summary>
    /// Draws the reply as it stands: its thinking and its words as bubbles. The list follows it down
    /// only if the end is already showing (TranscriptMode.Normal) - reading higher up is left alone.
    /// </summary>
    private void DrawReply()
    {
        string? turnId;
        string? text;
        lock (_replyGate)
        {
            turnId = _replyTurn;
            text = _replyText;
            _replyQueued = false;
        }

        if (turnId == null || text == null || turnId != _turnId || _transcript == null)
        {
            return;
        }

        var entries = Words(text, _settings?.ChatShowThinking == true).ToList();
        if (!entries.Any(e => e.Who == "Automaton"))
        {
            // Still thinking (shown or not): the reply's place is kept.
            entries.Add(new TranscriptEntry { Who = "Automaton", Text = "…", Accent = NeonTheme.Magenta });
        }

        if (_replyGroup.Length == 0) return;
        _transcript.ReplaceGroup(_replyGroup, entries.Select(entry => entry with
        {
            Key = _replyGroup + "/" + entry.Who,
            Group = _replyGroup
        }));
        NotifyTranscriptChanged();
    }

    private void OnActivity(string turnId, string line)
    {
        RunOnUiThread(() =>
        {
            if (turnId == _turnId)
            {
                SetStatus(line);
            }
        });
    }

    private void OnTurnFinished(string turnId, ChatTranscript? transcript, string? error)
    {
        RunOnUiThread(() =>
        {
            if (turnId != _turnId)
            {
                return;
            }

            _turnId = null;
            _deskBusy = transcript?.IsProcessing == true;
            SetTurnRunning(false);
            if (transcript != null && transcript.Messages.Count > 0)
            {
                if (_historyLimit > MessagesShown) _ = LoadAsync();
                else Render(transcript);
                SetStatus(string.Empty);
            }
            else
            {
                _transcript?.Add(Note(error ?? "The turn ended."));
                NotifyTranscriptChanged();
                ScrollToEnd();
                SetStatus(string.Empty);
            }
        });
    }

    // ---- Prompts ----

    private void OnPromptAsked(DirectorChatPrompt prompt) => RunOnUiThread(() =>
    {
        if (prompt.Permission != null)
        {
            AskPermission(prompt, prompt.Permission);
        }
        else if (prompt.Question != null)
        {
            AskQuestion(prompt, prompt.Question);
        }
    });

    private void AskPermission(DirectorChatPrompt prompt, ChatPermissionRequest permission)
    {
        var what = permission.Patterns.Count == 0 ? permission.Permission : $"{permission.Permission}: {string.Join(", ", permission.Patterns)}";
        new AlertDialog.Builder(this)
            .SetTitle("The chat asks permission")!
            .SetMessage(what)!
            .SetPositiveButton("Allow", (_, _) => _ = _chat?.AnswerPermissionAsync(prompt, true))!
            .SetNegativeButton("Refuse", (_, _) => _ = _chat?.AnswerPermissionAsync(prompt, false))!
            .SetCancelable(false)!
            .Show();
    }

    private void AskQuestion(DirectorChatPrompt prompt, ChatQuestion question)
    {
        var builder = new AlertDialog.Builder(this).SetTitle(question.Question)!.SetCancelable(false)!;
        if (question.Options.Count > 0 && !question.MultiSelect)
        {
            var labels = question.Options.Select(o => string.IsNullOrWhiteSpace(o.Description) ? o.Label : $"{o.Label} - {o.Description}").ToArray();
            builder.SetItems(labels, (_, e) =>
            {
                var choice = question.Options[e.Which].Label;
                _ = _chat?.AnswerQuestionAsync(prompt, choice, new[] { choice });
            });
        }
        else if (question.Options.Count > 0)
        {
            var labels = question.Options.Select(o => o.Label).ToArray();
            var chosen = new bool[labels.Length];
            builder.SetMultiChoiceItems(labels, chosen, (_, e) => chosen[e.Which] = e.IsChecked);
            builder.SetPositiveButton("Answer", (_, _) =>
            {
                var selected = labels.Where((_, i) => chosen[i]).ToList();
                _ = _chat?.AnswerQuestionAsync(prompt, string.Join(", ", selected), selected);
            });
        }
        else
        {
            var input = new EditText(this);
            builder.SetView(input);
            builder.SetPositiveButton("Answer", (_, _) => _ = _chat?.AnswerQuestionAsync(prompt, input.Text ?? string.Empty, Array.Empty<string>()));
        }

        builder.Show();
    }

    // ---- Connection, Live and the Director (XADVPS.md §0f) ----

    /// <summary>
    /// The connection is started from here now the app opens on this screen: the service that keeps
    /// it alive, the client, and a nudge to cut a reconnect backoff short.
    /// </summary>
    private void EnsureConnection()
    {
        var settings = DirectorApp.Settings(this);
        if (!settings.IsComplete)
        {
            SetStatus("Not set up. Swipe to Settings and enter the master address, port and shared key.");
            AutomatonDebug.LogInfo("ChatActivity.EnsureConnection: settings incomplete");
            return;
        }

        AskForNotificationPermission();
        DirectorConnectionService.Ensure(this);
        var client = DirectorApp.Client(this);
        client.Start();
        client.Nudge("the Chat screen came to the front");
    }

    /// <summary>
    /// The phone talks to the device whose chat is open: its Director and its live voice. "Talking to"
    /// in Settings follows.
    /// </summary>
    private void FollowChatDevice()
    {
        if (_session == null || _settings == null || string.IsNullOrWhiteSpace(_settings.ChatDeviceId))
        {
            return;
        }

        if (string.Equals(_session.TargetDeviceId, _settings.ChatDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatActivity.FollowChatDevice: talking to {_settings.ChatDeviceId} now (was '{_session.TargetDeviceId}')");
        _session.TargetDeviceId = _settings.ChatDeviceId;
    }

    private void ResumeVoice()
    {
        AutomatonDebug.LogInfo("ChatActivity.ResumeVoice: Entry");
        _isResumed = true;
        _session = DirectorApp.Session(this);
        _session.DirectorSaid += OnDirectorSaid;
        _session.DirectorEvent += OnDirectorEvent;
        _live = DirectorApp.Live(this);
        _live.Changed += OnLiveChanged;
        _live.StatusChanged += OnLiveStatus;
        _live.Heard += OnLiveHeard;
        FollowChatDevice();
        RenderVoiceButtons();
        AutomatonDebug.LogInfo("ChatActivity.ResumeVoice: Exit");
    }

    private void PauseVoice()
    {
        AutomatonDebug.LogInfo("ChatActivity.PauseVoice: Entry");
        _isResumed = false;
        if (_session != null)
        {
            _session.DirectorSaid -= OnDirectorSaid;
            _session.DirectorEvent -= OnDirectorEvent;
        }

        // Live voice carries on with the screen off or another app in front: it is a call, not a page.
        if (_live != null)
        {
            _live.Changed -= OnLiveChanged;
            _live.StatusChanged -= OnLiveStatus;
            _live.Heard -= OnLiveHeard;
        }

        AutomatonDebug.LogInfo("ChatActivity.PauseVoice: Exit");
    }

    /// <summary>The Director toggle is on and there is a chat for it to be about.</summary>
    private bool DirectorMode => _settings?.ChatDirector == true && !IsNewChat && !string.IsNullOrWhiteSpace(_settings.ChatStateId);

    private void RenderVoiceButtons()
    {
        if (_settings == null)
        {
            return;
        }

        if (_directorButton != null)
        {
            var on = _settings.ChatDirector;
            var accent = on ? NeonTheme.Violet : NeonTheme.Dim;
            _directorButton.Background = NeonTheme.PillButton(this, accent);
            _directorButton.SetTextColor(accent);
        }

        if (_composer != null)
        {
            _composer.Hint = DirectorMode ? "Message this chat's Director…" : "Message this chat…";
        }

        if (_sendButton != null)
        {
            _sendButton.Text = DirectorMode ? "To Director" : "Send";
        }

        var live = _live?.IsOn == true;
        if (_liveButton != null)
        {
            var accent = live ? NeonTheme.Lime : NeonTheme.Cyan;
            _liveButton.Text = live ? "Live ●" : "Live";
            _liveButton.Background = NeonTheme.PillButton(this, accent);
            _liveButton.SetTextColor(accent);
        }
    }

    /// <summary>
    /// The Director toggle, as in the desktop composer: on, what is typed or said goes to this chat's
    /// Director rather than the chat's model. Remembered.
    /// </summary>
    private void ToggleDirector()
    {
        if (_settings == null)
        {
            return;
        }

        _settings.ChatDirector = !_settings.ChatDirector;
        AutomatonDebug.LogInfo($"ChatActivity.ToggleDirector: now {_settings.ChatDirector}");
        RenderVoiceButtons();

        // A live conversation is with one or the other; it ends here and starts again on a tap.
        if (_live?.IsOn == true)
        {
            _live.Stop("You switched between the chat and its Director.");
        }

        Toast.MakeText(
            this,
            _settings.ChatDirector ? "Talking to this chat's Director." : "Talking to the chat.",
            ToastLength.Short)?.Show();
    }

    private void ToggleLive()
    {
        AutomatonDebug.LogInfo($"ChatActivity.ToggleLive: on={_live?.IsOn}");
        if (_live == null || _session == null || _settings == null)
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
            AutomatonDebug.LogInfo("ChatActivity.ToggleLive: asking for the microphone");
            RequestPermissions([Manifest.Permission.RecordAudio], RecordAudioRequestCode);
            return;
        }

        if (IsNewChat || string.IsNullOrWhiteSpace(_settings.ChatStateId))
        {
            Toast.MakeText(this, "Open a chat first - a new one needs its first message typed.", ToastLength.Short)?.Show();
            return;
        }

        FollowChatDevice();
        if (!_session.IsAttached)
        {
            Toast.MakeText(this, $"Not connected to {_deviceName} yet.", ToastLength.Short)?.Show();
            return;
        }

        _liveLine = "Starting live voice…";
        SetStatus(_liveLine);
        var director = DirectorMode;
        AutomatonDebug.LogInfo($"ChatActivity.ToggleLive: starting with {(director ? "the chat's Director" : "the chat")} {_settings.ChatStateId} on {_deviceName}");
        _ = _live.StartAsync(_session, _settings.ChatStateId, director);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        if (requestCode == PostNotificationsRequestCode)
        {
            AutomatonDebug.LogInfo($"ChatActivity.OnRequestPermissionsResult: notifications granted={granted}");
            if (granted)
            {
                _ = DirectorApp.Inbox(this).RequestAsync();
            }
            return;
        }

        if (requestCode != RecordAudioRequestCode)
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatActivity.OnRequestPermissionsResult: microphone granted={granted}");
        SetStatus(granted ? "Microphone ready. Tap Live to talk." : "Live voice needs the microphone.");
    }

    /// <summary>
    /// Allows inbox alerts and the connection service's notification. The connection runs either way.
    /// </summary>
    private void AskForNotificationPermission()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu || _askedNotifications)
        {
            return;
        }

        _askedNotifications = true;
        if (CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted)
        {
            return;
        }

        AutomatonDebug.LogInfo("ChatActivity.AskForNotificationPermission: requesting");
        RequestPermissions([Manifest.Permission.PostNotifications], PostNotificationsRequestCode);
    }

    private void OnLiveChanged(bool on, string message)
    {
        RunOnUiThread(() =>
        {
            AutomatonDebug.LogInfo($"ChatActivity.OnLiveChanged: on={on} - {message}");
            _transcript?.Add(Note(on
                ? (DirectorMode ? "Live with this chat's Director - just talk, and talk over it to interrupt." : "Live - just talk, and talk over the reply to interrupt.")
                : message));
            NotifyTranscriptChanged();
            _liveLine = on ? "Listening" : string.Empty;
            _liveThinking = false;
            SetStatus(_liveLine);
            RenderBusy();
            RenderVoiceButtons();

            // What was said live is in the chat now; the device's own record shows it whole.
            if (!on && !DirectorMode && !string.IsNullOrWhiteSpace(_settings?.ChatStateId))
            {
                _ = LoadAsync();
            }
        });
    }

    private void OnLiveStatus(string state, string line)
    {
        RunOnUiThread(() =>
        {
            _liveLine = line;
            _liveThinking = string.Equals(state, "thinking", StringComparison.OrdinalIgnoreCase);
            SetStatus(line);
            RenderBusy();
        });
    }

    private void OnLiveHeard(string text)
    {
        RunOnUiThread(() =>
        {
            _transcript?.Add(new TranscriptEntry { Who = "You", Text = text, Accent = NeonTheme.Cyan });
            NotifyTranscriptChanged();
        });
    }

    /// <summary>
    /// The Director's words (a typed message's answer, or live voice's), or a live reply from the chat:
    /// shown in the conversation. The Director's unprompted news shows only while the toggle is on.
    /// </summary>
    private void OnDirectorSaid(string text)
    {
        RunOnUiThread(() =>
        {
            if (!_isResumed || _transcript == null || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var live = _live?.IsOn == true;
            if (!DirectorMode && !live && !_awaitingDirector)
            {
                AutomatonDebug.Log("ChatActivity.OnDirectorSaid: the Director spoke while the toggle is off; not shown here");
                return;
            }

            var fromDirector = DirectorMode || _awaitingDirector;
            var entry = new TranscriptEntry
            {
                Who = fromDirector ? "Director" : "Automaton",
                Text = text,
                Accent = fromDirector ? NeonTheme.Violet : NeonTheme.Magenta
            };

            // A typed message to the Director left a placeholder; the answer takes its place.
            if (_awaitingDirector)
            {
                _awaitingDirector = false;
                RenderBusy();
                _transcript.ReplaceGroup(_directorGroup, [entry with { Key = _directorGroup, Group = _directorGroup }]);
            }
            else
            {
                _transcript.Add(entry);
            }

            NotifyTranscriptChanged();
        });
    }

    private void OnDirectorEvent(string kind, string text)
    {
        RunOnUiThread(() =>
        {
            if (!_isResumed || !string.Equals(kind, DirectorEventKinds.Status, StringComparison.Ordinal))
            {
                return;
            }

            if (_awaitingDirector || DirectorMode)
            {
                SetStatus(string.IsNullOrWhiteSpace(text) ? _liveLine : text);
            }
        });
    }

    /// <summary>A typed message for this chat's Director: shown, sent, and answered by <see cref="OnDirectorSaid"/>.</summary>
    private async Task SendToDirectorAsync(string text)
    {
        if (_session == null || _settings == null || _transcript == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatActivity.SendToDirectorAsync: {text.Length} chars about chat {_settings.ChatStateId}");
        FollowChatDevice();
        _transcript.Add(new TranscriptEntry { Who = "You → Director", Text = text, Accent = NeonTheme.Cyan });
        var directorGroup = _directorGroup = Guid.NewGuid().ToString("N");
        _transcript.Add(new TranscriptEntry { Who = "Director", Text = "…", Accent = NeonTheme.Violet, Key = directorGroup, Group = directorGroup });
        NotifyTranscriptChanged();
        ScrollToEnd();
        _awaitingDirector = true;
        RenderBusy();
        SetStatus("Asking the Director…");

        if (!await _session.SendAsync(text, _settings.ChatStateId))
        {
            AutomatonDebug.LogWarning("ChatActivity.SendToDirectorAsync: not sent");
            RunOnUiThread(() =>
            {
                _awaitingDirector = false;
                RenderBusy();
                _transcript.ReplaceGroup(directorGroup, [Note("Not sent: not connected.") with { Key = directorGroup, Group = directorGroup }]);
                NotifyTranscriptChanged();
                SetStatus(string.Empty);
            });
        }
    }

    // ---- Helpers ----


    /// <summary>Lights the busy bar while anything is on its way, and puts it out when nothing is.</summary>
    private void RenderBusy()
    {
        if (_busy == null)
        {
            return;
        }

        var busy = _loading || _turnRunning || _awaitingDirector || _deskBusy || _liveThinking;
        if (_earlier != null) _earlier.Enabled = !_loading && !_turnRunning && _historyLimit < 400;
        var wanted = busy ? ViewStates.Visible : ViewStates.Invisible;
        if (_busy.Visibility != wanted)
        {
            AutomatonDebug.Log($"ChatActivity.RenderBusy: {(busy ? "busy" : "idle")} (load={_loading}, turn={_turnRunning}, director={_awaitingDirector}, desk={_deskBusy}, live={_liveThinking})");
            _busy.Visibility = wanted;
        }
    }

    private void SetTurnRunning(bool running)
    {
        _turnRunning = running;
        if (_sendButton != null)
        {
            _sendButton.Visibility = running ? ViewStates.Gone : ViewStates.Visible;
        }

        if (_stopButton != null)
        {
            _stopButton.Visibility = running ? ViewStates.Visible : ViewStates.Gone;
        }

        RenderBusy();
    }

    private void SetStatus(string text)
    {
        if (_status != null)
        {
            _status.Text = text;
        }
    }

    /// <summary>
    /// Shows the very end - the bottom of the last bubble, not its top, which SetSelection gave and
    /// a long reply made jump. For the next layout the list is told to always follow the end, then
    /// left to follow it only while it shows.
    /// </summary>
    private void NotifyTranscriptChanged()
    {
        if (_transcript == null || _transcriptList == null) return;
        var list = _transcriptList;
        var firstPosition = list.FirstVisiblePosition;
        var first = list.GetChildAt(0);
        var anchor = TranscriptAdapter.BoundId(first);
        var top = first?.Top ?? list.PaddingTop;
        var last = list.GetChildAt(list.ChildCount - 1);
        var atEnd = !_touchingTranscript && (_notifiedCount == 0 || (list.LastVisiblePosition >= _notifiedCount - 1 &&
            last != null && last.Bottom <= list.Height - list.PaddingBottom + NeonTheme.Dip(this, 16)));
        CancelTailFollow();
        _transcript.NotifyDataSetChanged();
        _notifiedCount = _transcript.Count;
        if (atEnd) ScrollToEnd();
        else if (_transcript.Count > 0)
        {
            var position = anchor is { } id ? _transcript.FindPosition(id) : -1;
            list.SetSelectionFromTop(position >= 0 ? position : Math.Clamp(firstPosition, 0, _transcript.Count - 1), top - list.PaddingTop);
        }
    }

    private void CancelTailFollow()
    {
        if (_transcriptList is not { } list) return;
        list.TranscriptMode = TranscriptMode.Disabled;
        if (_tailLayout != null && list.ViewTreeObserver is { IsAlive: true } observer)
            observer.GlobalLayout -= _tailLayout;
        _tailLayout = null;
    }

    private void ScrollToEnd()
    {
        var list = _transcriptList;
        if (list == null || _transcript == null || _transcript.Count == 0) return;
        CancelTailFollow();
        // Follow one layout only. Touching the list cancels it immediately; no delayed
        // 400 ms callback can take scrolling back from the person reading the chat.
        _tailLayout = (_, _) => CancelTailFollow();
        if (list.ViewTreeObserver is { IsAlive: true } observer)
            observer.GlobalLayout += _tailLayout;
        list.TranscriptMode = TranscriptMode.AlwaysScroll;
        list.RequestLayout();
    }
}
