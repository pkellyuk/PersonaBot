using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Android;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidHelper;

[assembly: UsesPermission(Manifest.Permission.Internet)]

namespace PersonaBot;

[Activity(Label = "PersonaBot", Icon = "@drawable/personabot_icon", MainLauncher = true, Exported = true,
    Theme = "@style/PersonaBotTheme", WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed partial class MainActivity : Activity
{
    private enum Tab { Chats, Screen, Settings }
    private readonly Android.AndroidKeyStore _vault = new();
    private ISharedPreferences _preferences = null!;
    private CompanionClient? _client;
    private CompanionDirectoryAccess? _savedDirectory;
    private string? _pcName;
    private string? _pairName;
    private string? _scannedCode;
    private Tab _tab;
    private Tab _settingsReturnTab = Tab.Chats;
    private Button _settingsButton = null!;
    private CompanionChat? _selected;
    private string? _mainDisplay;
    private bool _useMainDisplay;
    private IReadOnlyList<CompanionMachine> _machines = [];
    private CancellationTokenSource? _page;
    private VpsTouchpadView? _screen;
    private (CompanionChatKey? Chat, string Machine, byte[] Jpeg)? _lastScreen;
    private FrameLayout _pageHost = null!;
    private LinearLayout _body = null!;
    private LinearLayout _nav = null!;
    private TextView _connection = null!;
    private bool _screenControlsExpanded = true;
    private readonly Dictionary<CompanionChatKey, string> _drafts = [];
    private readonly Dictionary<CompanionChatKey, (string Text, Guid Id, CompanionUpload? Upload)> _pending = [];
    private readonly Dictionary<CompanionChatKey, HistoryPosition> _historyPositions = [];
    private (CompanionChatKey Key, IReadOnlyList<CompanionMessage> Messages)? _chatPreview;
    private int _chatListOffset;
    private Action? _saveScroll;

    private sealed record HistoryPosition(List<CompanionMessage> Older, int? Earlier, int? Offset);

    protected override void OnCreate(global::Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _preferences = GetSharedPreferences("companion", FileCreationMode.Private)!;
        LoadPalette(_preferences.GetString("theme", null));
        _navigation = Enum.TryParse<NavigationMode>(_preferences.GetString("navigation", null), out var mode) &&
            Enum.IsDefined(mode) ? mode : NavigationMode.Buttons;
        _botId = _preferences.GetString("selected-bot", null);
        _screenControlsExpanded = _preferences.GetBoolean("screen-controls-expanded", true);
        try
        {
            if (_preferences.GetString("device", null) is { } sealedCode)
            {
                if (_preferences.GetString("directory", null) is { } sealedDirectory)
                {
                    try { _savedDirectory = JsonSerializer.Deserialize<CompanionDirectoryAccess>(_vault.Unprotect(sealedDirectory)); }
                    catch (Exception ex) when (ex is JsonException or FormatException or Java.Lang.Exception or InvalidOperationException) { }
                }
                _client = new CompanionClient(_vault.Unprotect(sealedCode), _savedDirectory);
            }
            _pcName = _preferences.GetString("pc", null);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or Java.Lang.Exception or InvalidOperationException)
        {
            _client = null;
        }
        _tab = _client == null ? Tab.Settings : Tab.Chats;
        var root = Column();
        root.SetBackgroundColor(Canvas);
        root.SetFitsSystemWindows(true);
        var header = new LinearLayout(this);
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(16), Dp(10), Dp(16), Dp(10));
        var logo = new ImageView(this);
        logo.SetImageResource(AndroidCompanion.Resource.Drawable.personabot_icon);
        header.AddView(logo, new LinearLayout.LayoutParams(Dp(32), Dp(32)) { RightMargin = Dp(8) });
        var words = Column();
        var title = Label("", 22, bold: true);
        title.SetSingleLine(true);
        title.Ellipsize = TextUtils.TruncateAt.End;
        _connection = Label("", 12, Muted);
        _connection.SetSingleLine(true);
        _connection.Ellipsize = TextUtils.TruncateAt.Middle;
        words.AddView(title);
        words.AddView(_connection);
        header.AddView(words, new LinearLayout.LayoutParams(0, -2, 1));
        _screensMenu = ActionButton("▣");
        _screensMenu.ContentDescription = "Screens";
        _screensMenu.SetPadding(0, 0, 0, 0);
        _screensMenu.Click += (_, _) => ChooseScreen();
        header.AddView(_screensMenu, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(8) });
        _settingsButton = ActionButton("⚙");
        _settingsButton.SetPadding(0, 0, 0, 0);
        _settingsButton.Click += (_, _) => Show(_tab == Tab.Settings ? _settingsReturnTab : Tab.Settings);
        header.AddView(_settingsButton, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(6) });
        root.AddView(header);
        _pageHost = new FrameLayout(this);
        _body = CreatePageBody();
        _pageHost.AddView(_body, new FrameLayout.LayoutParams(-1, -1));
        root.AddView(_pageHost, new LinearLayout.LayoutParams(-1, 0, 1));
        _nav = new LinearLayout(this);
        _nav.SetPadding(Dp(10), Dp(6), Dp(10), Dp(8));
        _nav.SetBackgroundColor(Surface);
        root.AddView(_nav);
        SetContentView(WithMascot(root));
        _paintHeader = () =>
        {
            root.SetBackgroundColor(Canvas);
            _nav.SetBackgroundColor(Surface);
            using var wordmark = new global::Android.Text.SpannableString("PersonaBot");
            wordmark.SetSpan(new global::Android.Text.Style.ForegroundColorSpan(Accent), 7, 10, SpanTypes.ExclusiveExclusive);
            title.SetTextColor(Ink);
            title.SetText(wordmark, TextView.BufferType.Spannable);
            _connection.SetTextColor(Muted);
            PaintButton(_screensMenu, primary: false);
            PaintButton(_settingsButton, primary: false);
            _mascotSpeech.SetFill(Raised);
            _mascotSpeech.SetTextColor(Ink);
            PaintSystemBars();
        };
        _paintHeader();
        root.ViewTreeObserver!.GlobalLayout += (_, _) =>
        {
            var keyboard = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? root.RootWindowInsets?.IsVisible(WindowInsets.Type.Ime()) == true
                : KeyboardCovers(root);
            if (_keyboardOpen != keyboard)
            {
                _keyboardOpen = keyboard;
                _screenChatImeChanged?.Invoke();
            }
            var headerVisibility = _keyboardOpen && _tab == Tab.Screen ? ViewStates.Gone : ViewStates.Visible;
            if (header.Visibility != headerVisibility) header.Visibility = headerVisibility;
            UpdateNavigationVisibility();
        };
    }

    protected override void OnStart()
    {
        base.OnStart();
        _mascotForeground = true;
        Show(_tab);
    }

    protected override void OnStop()
    {
        EndPhoneGuide();
        _mascotForeground = false;
        StopMascotFlight();
        PositionMascot();
        EndPage();
        base.OnStop();
    }

    private void EndPage()
    {
        _botPopup?.Dismiss();
        ResetSwipe();
        _saveScroll?.Invoke();
        _saveScroll = null;
        var page = _page;
        _page = null;
        page?.Cancel();
        page?.Dispose();
        _screen?.ClearPicture();
        _screen = null;
    }

    private void Show(Tab tab)
    {
        var previousTab = _tab;
        if (tab != Tab.Screen) EndPhoneGuide();
        StopMascotFlight();
        _openHelper = null;
        _mascotAvoid = null;
        _screenChatImeChanged = null;
        SayOnScreen(null, CancellationToken.None);
        EndPage();
        _page = new();
        var token = _page.Token;
        if (tab == Tab.Settings && _tab != Tab.Settings) _settingsReturnTab = _tab;
        _tab = tab;
        _connection.Visibility = tab == Tab.Screen && _client != null ? ViewStates.Invisible : ViewStates.Visible;
        _settingsButton.Text = tab == Tab.Settings ? "‹" : "⚙";
        _settingsButton.ContentDescription = tab == Tab.Settings ? "Back from settings" : "Settings";
        UpdateNavigationVisibility();
        _body.RemoveAllViews();
        _nav.RemoveAllViews();
        _connection.Text = _client == null ? "No PC paired" : _pcName ?? "Paired PC";
        foreach (var item in DisplayTabs)
        {
            var button = ActionButton(item.ToString(), primary: tab == item);
            var slot = new LinearLayout.LayoutParams(0, Dp(46), 1) { LeftMargin = Dp(3), RightMargin = Dp(3) };
            _nav.AddView(button, slot);
            button.Click += (_, _) => Show(item);
        }
        SetMascotAnchor(_body, token);
        RenderPage(tab, token);
        if (previousTab != tab) FlyMascot(tab > previousTab);
    }

    private LinearLayout CreatePageBody()
    {
        var body = Column();
        body.SetPadding(Dp(14), Dp(12), Dp(14), Dp(10));
        body.SetBackgroundColor(Canvas);
        return body;
    }

    private void RenderPage(Tab tab, CancellationToken token)
    {
        _body.SetBackgroundColor(Canvas);
        _body.SetPadding(Dp(14), Dp(12), Dp(14), Dp(10));
        if (tab == Tab.Settings) ShowSettings(token);
        else if (_client == null)
        {
            _body.AddView(Label(tab == Tab.Chats ? "Chats" : "Screen", 26, bold: true));
            _body.AddView(Label("Pair with PersonaBot on your PC to get started.", 15, Muted));
            var pair = ActionButton("Open settings", primary: true);
            pair.Click += (_, _) => Show(Tab.Settings);
            _body.AddView(pair);
        }
        else if (tab == Tab.Screen) ShowScreen(_client, token);
        else if (_selected == null) ShowChats(_client, token);
        else ShowChat(_client, _selected, token);
    }

    private void ShowSettings(CancellationToken token)
    {
        var content = ScrollBody();
        content.AddView(Label("Settings", 26, bold: true));
        AddSpaced(content, AppearanceSetting());
        AddSpaced(content, NavigationSetting());
        AddSpaced(content, MascotSetting());
        var status = Label(_client == null ? "On Windows, open Phone and generate a pairing code." : $"Paired with {_pcName ?? "your PC"}", 14, Muted);
        content.AddView(status);
        if (_client is { } paired)
        {
            var remote = Label(RemoteStatus(paired), 14, Muted);
            AddSpaced(content, Card(Label("Connection", 16, bold: true), Label($"Local · {paired.Address}", 14, Muted), remote));
            var details = Column();
            AddSpaced(content, details);
            var forget = ActionButton("Forget this PC");
            forget.Click += (_, _) =>
            {
                var dialog = Dialog();
                dialog.SetTitle("Forget this PC?");
                dialog.SetMessage("To reconnect, pair again from PersonaBot on Windows.");
                dialog.SetNegativeButton("Cancel", (_, _) => { });
                dialog.SetPositiveButton("Forget", (_, _) =>
                {
                    _preferences.Edit()!.Clear()!.PutString("navigation", _navigation.ToString())!.PutString("theme", _theme.Id)!.Commit();
                    _client = null;
                    _savedDirectory = null;
                    _pcName = null;
                    _selected = null;
                    _botId = null;
                    _bots = [];
                    _chats = [];
                    _hasOverview = false;
                    _lastScreen = null;
                    _chatPreview = null;
                    _mainDisplay = null;
                    _useMainDisplay = false;
                    _machines = [];
                    _drafts.Clear();
                    _pending.Clear();
                    _attachments.Clear();
                    Show(Tab.Settings);
                    _historyPositions.Clear();
                    _chatListOffset = 0;
                });
                dialog.Show();
            };
            AddSpaced(content, forget);
            void DrawMachines()
            {
                remote.Text = RemoteStatus(paired);
                details.RemoveAllViews();
                foreach (var vm in _machines)
                {
                    var info = $"{vm.State}" + (vm.Cpus is { } cpus && vm.MemoryMb is { } ram ? $" · {cpus} CPUs · {ram:N0} MB RAM" : "");
                    AddSpaced(details, Card(Label(vm.Name, 16, bold: true), Label(info, 14, Muted),
                        Label(vm.Display ?? "Display unavailable", 13, Muted)));
                }
            }
            if (_hasOverview) DrawMachines();
            _ = RefreshAsync(paired, new("overview"), token, _ => DrawMachines(), status, TimeSpan.FromSeconds(5));
            return;
        }
        var name = Field("Phone name", _pairName ?? global::Android.OS.Build.Model ?? "Android phone");
        var code = Field("Pairing code", _scannedCode ?? "");
        if (!token.IsCancellationRequested) _scannedCode = null;
        code.InputType = InputTypes.ClassText | InputTypes.TextVariationPassword;
        code.ImportantForAutofill = ImportantForAutofill.No;
        var pair = ActionButton("Request pairing", primary: true);
        var scan = ActionButton("Scan QR code");
        scan.Visibility = PackageManager?.HasSystemFeature("android.hardware.camera") == true ? ViewStates.Visible : ViewStates.Gone;
        scan.Click += (_, _) =>
        {
            _pairName = name.Text;
            HideKeyboard(code);
            StartActivityForResult(new Intent(this, typeof(PairingScannerActivity)), 1);
        };
        AddSpaced(content, Card(Label("Connect on the same Wi-Fi", 16, bold: true), name, scan, code, pair));
        pair.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { status.Text = "Enter a name for this phone."; return; }
            pair.Enabled = false;
            try
            {
                var host = new CompanionClient(code.Text ?? "");
                HideKeyboard(code);
                status.Text = "Waiting for approval on the PC…";
                var result = await host.RequestAsync(new("pair", DeviceName: name.Text.Trim()), token);
                if (token.IsCancellationRequested) return;
                if (result.DeviceCode is not { } granted) { status.Text = result.Error ?? "The PC could not pair this phone."; return; }
                var client = new CompanionClient(granted, result.Directory);
                var edit = _preferences.Edit()!.PutString("device", _vault.Protect(granted))!.PutString("pc", result.Pc)!;
                if (result.Directory is { } directory) edit.PutString("directory", _vault.Protect(JsonSerializer.Serialize(directory)));
                else edit.Remove("directory");
                if (!edit.Commit())
                    throw new InvalidOperationException("The pairing could not be saved.");
                _client = client;
                _savedDirectory = result.Directory;
                _pcName = result.Pc;
                Show(Tab.Chats);
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is FormatException or Java.Lang.Exception or InvalidOperationException)
            {
                if (!token.IsCancellationRequested) status.Text = ex is FormatException ? "Enter the full code shown on the PC."
                    : "Pairing failed. Check the PC, then generate a new code.";
            }
            finally { pair.Enabled = true; }
        };
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == ChatAttachmentPicker)
        {
            var chat = _attachmentTarget;
            _attachmentTarget = null;
            if (resultCode == Result.Ok && chat != null && data?.Data is { } uri) _ = StageChatAttachmentAsync(chat, uri);
            return;
        }
        if (requestCode != 1 || resultCode != Result.Ok || _client != null) return;
        _scannedCode = data?.GetStringExtra("pairing-code");
        if (_page != null) Show(Tab.Settings);
    }

    private void ShowChats(CompanionClient client, CancellationToken token)
    {
        var heading = new LinearLayout(this);
        heading.SetGravity(GravityFlags.CenterVertical);
        var picker = BotPicker();
        heading.AddView(picker, new LinearLayout.LayoutParams(Dp(46), Dp(46)) { RightMargin = Dp(8) });
        heading.AddView(Label("Chats", 26, bold: true), new LinearLayout.LayoutParams(0, -2, 1));
        var create = ActionButton("+ New chat", primary: true);
        create.Enabled = false;
        heading.AddView(create, new LinearLayout.LayoutParams(-2, Dp(42)));
        _body.AddView(heading);
        var status = Label("Connecting to your PC…", 13, Muted);
        _body.AddView(status);
        create.Click += (_, _) => ChooseNewChat(client, create, status, token);
        var scroll = new ScrollView(this);
        var rows = Column();
        scroll.AddView(rows);
        _body.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        SetMascotAnchor(scroll, token);
        _saveScroll = () => { if (rows.ChildCount > 0) _chatListOffset = scroll.ScrollY; };
        IReadOnlyList<CompanionChat>? current = null;
        void DrawChats()
        {
            UpdateBotPicker(picker);
            create.Enabled = !token.IsCancellationRequested && !_creatingChat && _supportsNewChat && _bots.Count > 0 && _machines.Count > 0;
            var chats = _botId == null ? _chats : _chats.Where(chat => chat.Key.PersonaId == _botId).ToArray();
            if (current != null && current.SequenceEqual(chats)) return;
            current = chats;
            var offset = rows.ChildCount == 0 ? _chatListOffset : scroll.ScrollY;
            rows.RemoveAllViews();
            if (chats.Count == 0) AddSpaced(rows, Label(_supportsNewChat ? "No chats yet."
                : "Open a chat on the PC to see it here.", 15, Muted));
            foreach (var chat in chats)
            {
                var title = Label(chat.Title, 16, bold: true);
                var bot = Label($"{chat.Persona} · {chat.Machine}", 13, PersonaColour(chat.Colour));
                var titleRow = new LinearLayout(this);
                titleRow.SetGravity(GravityFlags.CenterVertical);
                titleRow.AddView(title, new LinearLayout.LayoutParams(0, -2, 1));
                if (chat.RunStatus is { } state)
                    titleRow.AddView(Label($"● {state}", 12, state == "Working" ? Accent : Amber, bold: true),
                        new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(8) });
                var card = Card(titleRow, bot);
                card.Clickable = true;
                card.Focusable = true;
                card.Click += (_, _) => OpenChat(chat);
                card.LongClick += (_, e) =>
                {
                    e.Handled = _supportsChatCommands;
                    if (e.Handled) ShowChatManagement(client, chat, status, token, DrawChats);
                };
                AddSpaced(rows, card);
            }
            scroll.Post(() => scroll.ScrollTo(0, offset));
        }
        if (_hasOverview) DrawChats();
        _ = RefreshAsync(client, new("overview"), token, _ => DrawChats(), status, TimeSpan.FromSeconds(3));
    }

    private void ShowChat(CompanionClient client, CompanionChat chat, CancellationToken token)
    {
        var back = ActionButton("‹");
        back.ContentDescription = "Back to chats";
        back.Click += (_, _) => { _selected = null; Show(Tab.Chats); };
        var toolbar = new LinearLayout(this);
        toolbar.SetGravity(GravityFlags.CenterVertical);
        toolbar.AddView(back, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { RightMargin = Dp(6) });
        toolbar.AddView(BotPicker(chat), new LinearLayout.LayoutParams(Dp(46), Dp(46)) { RightMargin = Dp(8) });
        var identity = Column();
        var chatTitle = Label(chat.Title, 18, bold: true);
        chatTitle.SetMaxLines(2);
        chatTitle.Ellipsize = TextUtils.TruncateAt.End;
        identity.AddView(chatTitle);
        var chatContext = Label($"{chat.Persona} · {chat.Machine}", 12, PersonaColour(chat.Colour));
        chatContext.SetSingleLine(true);
        chatContext.Ellipsize = TextUtils.TruncateAt.End;
        identity.AddView(chatContext);
        toolbar.AddView(identity, new LinearLayout.LayoutParams(0, -2, 1));
        var more = ActionButton("⋯");
        more.ContentDescription = "Chat actions";
        toolbar.AddView(more, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(6) });
        _body.AddView(toolbar);
        var status = Label("Loading chat…", 13, Muted);
        status.SetMaxLines(2);
        var activity = Card(status);
        AddSpaced(_body, activity);
        var scroll = new ScrollView(this);
        var transcript = Column();
        scroll.AddView(transcript);
        var transcriptLayer = new FrameLayout(this);
        transcriptLayer.AddView(scroll, new FrameLayout.LayoutParams(-1, -1));
        _body.AddView(transcriptLayer, new LinearLayout.LayoutParams(-1, 0, 1));
        var previousMessage = AddChatArrow(transcriptLayer, previous: true);
        var nextMessage = AddChatArrow(transcriptLayer, previous: false);
        if (!token.IsCancellationRequested) _mascotAvoid = nextMessage;
        SetMascotAnchor(scroll, token);
        var queue = BuildChatQueue(client, chat.Key, status, token);
        var composer = Field("Message PersonaBot", _drafts.GetValueOrDefault(chat.Key, ""));
        composer.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences;
        composer.SetMaxLines(4);
        var actions = new LinearLayout(this);
        var attach = ActionButton("+");
        attach.ContentDescription = "Attach file";
        attach.Enabled = false;
        attach.Click += (_, _) => { HideKeyboard(composer); PickChatAttachment(chat.Key); };
        var mic = ActionButton("🎙");
        mic.SetPadding(0, 0, 0, 0);
        mic.ContentDescription = "Dictate one message";
        var live = ActionButton("Live");
        live.SetPadding(0, 0, 0, 0);
        live.ContentDescription = "Start live voice";
        var stop = ActionButton("■");
        stop.ContentDescription = "Stop bot";
        stop.SetPadding(0, 0, 0, 0);
        stop.Enabled = false;
        var send = ActionButton("Send", primary: true);
        stop.SetTextColor(Danger);
        attach.SetPadding(0, 0, 0, 0);
        actions.AddView(attach, new LinearLayout.LayoutParams(Dp(36), Dp(44)));
        actions.AddView(mic, new LinearLayout.LayoutParams(Dp(40), Dp(44)) { LeftMargin = Dp(4) });
        actions.AddView(live, new LinearLayout.LayoutParams(Dp(46), Dp(44)) { LeftMargin = Dp(4) });
        actions.AddView(new View(this), new LinearLayout.LayoutParams(0, 0, 1));
        actions.AddView(stop, new LinearLayout.LayoutParams(Dp(38), Dp(44)) { RightMargin = Dp(5) });
        actions.AddView(send, new LinearLayout.LayoutParams(-2, Dp(44)));
        actions.SetGravity(GravityFlags.End);
        var suggestions = BuildCommandSuggestions(composer, token);
        var composePanel = Card();
        composePanel.AddView(suggestions);
        var staged = _attachments.GetValueOrDefault(chat.Key);
        var chip = ActionButton(staged == null ? "" : $"{staged.Name}  ×");
        chip.ContentDescription = staged == null ? "" : $"Remove attachment {staged.Name}";
        chip.SetSingleLine(true);
        chip.Ellipsize = TextUtils.TruncateAt.End;
        chip.Visibility = staged == null ? ViewStates.Gone : ViewStates.Visible;
        chip.Click += (_, _) =>
        {
            staged = null;
            _attachments.Remove(chat.Key);
            chip.Visibility = ViewStates.Gone;
        };
        AddSpaced(composePanel, chip, 4);
        var voiceStatus = Label("", 12, Accent);
        voiceStatus.SetMaxLines(2);
        voiceStatus.Visibility = ViewStates.Gone;
        AddSpaced(composePanel, voiceStatus, 4);
        AddSpaced(composePanel, composer, 4);
        AddSpaced(composePanel, actions, 4);
        _body.AddView(composePanel);
        UseChatVoice(client, chat, composer, mic, live, voiceStatus, token);
        string? runStatus = null;
        bool commandsAvailable = false;
        bool showThinking = _preferences.GetBoolean("chat-show-thinking", false);
        bool showTools = _preferences.GetBoolean("chat-show-tools", false);
        void UpdateSendLabel() => send.Text = ComposerCommands.Parse(composer.Text) != null
            ? "Run" : runStatus == null ? "Send" : "Queue";
        composer.TextChanged += (_, _) =>
        {
            _drafts[chat.Key] = composer.Text ?? "";
            UpdateSendLabel();
        };
        IReadOnlyList<CompanionMessage>? recent = token.IsCancellationRequested &&
            _chatPreview is { } preview && preview.Key == chat.Key ? preview.Messages : null;
        _historyPositions.TryGetValue(chat.Key, out var savedPosition);
        var older = savedPosition?.Older ?? [];
        int? earlier = savedPosition?.Earlier;
        bool loadingOlder = false;
        var historyVersion = 0;
        Button? loadEarlier = null;
        var cards = new List<(CompanionMessage Message, View Card)>();
        var images = new Dictionary<(int Position, DateTimeOffset Time), Bitmap>();
        _saveScroll = () =>
        {
            if (recent == null) return;
            var atEnd = transcript.Height - scroll.ScrollY - scroll.Height <= Dp(70);
            _historyPositions[chat.Key] = new(older, earlier, atEnd ? null : scroll.ScrollY);
        };

        int Bottom() => Math.Max(0, transcript.Height - scroll.Height);

        void UpdateArrows()
        {
            previousMessage.Visibility = (earlier.HasValue || scroll.ScrollY > 1) ? ViewStates.Visible : ViewStates.Gone;
            nextMessage.Visibility = scroll.ScrollY < Bottom() - 1 ? ViewStates.Visible : ViewStates.Gone;
            previousMessage.Enabled = nextMessage.Enabled = !loadingOlder;
            if (loadEarlier != null) loadEarlier.Enabled = !loadingOlder;
        }

        async Task LoadEarlierAsync(bool toStart = false, bool previousHuman = false)
        {
            if (loadingOlder || !earlier.HasValue || token.IsCancellationRequested) return;
            var version = historyVersion;
            var offset = scroll.ScrollY;
            var visible = cards.FirstOrDefault(entry => entry.Card.Bottom > offset);
            var anchorOffset = visible.Card == null ? 0 : offset - visible.Card.Top;
            CompanionMessage? previous = null;
            bool changed = false;
            loadingOlder = true;
            UpdateArrows();
            try
            {
                while (earlier is { } boundary)
                {
                    var reply = await client.RequestAsync(new("history", chat.Key, Before: boundary), token);
                    if (token.IsCancellationRequested || version != historyVersion) return;
                    if (reply.Error is { } error) { status.Text = error; break; }
                    var page = reply.Messages ?? [];
                    older.InsertRange(0, page);
                    // Every page must advance the cursor toward the beginning.
                    earlier = reply.Earlier is { } next && next < boundary ? next : null;
                    changed = true;
                    if (previousHuman) previous = page.LastOrDefault(message => message.Role == "You");
                    if (!toStart && (!previousHuman || previous != null)) break;
                }
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested && version == historyVersion) status.Text = "Could not load earlier messages.";
            }
            finally
            {
                loadingOlder = false;
                if (!token.IsCancellationRequested) UpdateArrows();
            }
            if (!changed || token.IsCancellationRequested || version != historyVersion) return;
            if (previous != null) Draw(0, previous, -Dp(8));
            else if ((toStart || previousHuman) && earlier == null) Draw(0);
            else Draw(offset, visible.Message, anchorOffset);
        }

        void Step(bool previous)
        {
            var mine = cards.Where(entry => entry.Message.Role == "You").Select(entry => (double)entry.Card.Top).ToArray();
            if (TranscriptNavigation.Target(mine, scroll.ScrollY, previous, Dp(8), Dp(12)) is { } y)
                scroll.ScrollTo(0, Math.Max(0, (int)y - Dp(8)));
            else if (previous && earlier.HasValue) _ = LoadEarlierAsync(previousHuman: true);
            else scroll.ScrollTo(0, previous ? 0 : Bottom());
        }

        previousMessage.Click += (_, _) => Step(previous: true);
        nextMessage.Click += (_, _) => Step(previous: false);
        previousMessage.LongClick += (_, press) =>
        {
            press.Handled = true;
            if (earlier.HasValue) _ = LoadEarlierAsync(toStart: true);
            else scroll.ScrollTo(0, 0);
        };
        nextMessage.LongClick += (_, press) => { press.Handled = true; scroll.ScrollTo(0, Bottom()); };
        scroll.ScrollChange += (_, _) => UpdateArrows();
        scroll.LayoutChange += (_, _) => UpdateArrows();

        void Draw(int? offset, CompanionMessage? anchor = null, int anchorOffset = 0)
        {
            transcript.RemoveAllViews();
            cards.Clear();
            loadEarlier = null;
            if (earlier.HasValue)
            {
                var load = ActionButton("Load earlier messages");
                load.Enabled = !loadingOlder;
                loadEarlier = load;
                load.Click += (_, _) => _ = LoadEarlierAsync();
                AddSpaced(transcript, load);
            }
            foreach (var message in older.Concat(recent ?? []).Distinct())
            {
                if ((message.Role == "Thinking" && !showThinking) || ((message.Role is "Tool" or "Result") && !showTools)) continue;
                var label = message.Role == "PersonaBot" ? chat.Persona : message.Role;
                var card = Card(Label($"{label} · {message.Time.ToLocalTime():HH:mm}", 12, message.Role == "You" ? Ink : Muted, bold: true),
                    RenderChatText(message));
                if (message.ImagePosition is { } imagePosition && !token.IsCancellationRequested)
                    AddChatImage(card, client, chat.Key, imagePosition, message.Time, images, token);
                card.Background = message.Role switch
                {
                    "You" => Shape(SelectedSurface, border: Line),
                    "Thinking" => Shape(Mix(Surface, Color.Rgb(157, 125, 240), .12f), border: Line),
                    "Tool" or "Result" => Shape(Mix(Surface, Color.Rgb(70, 180, 140), .13f), border: Line),
                    "Error" => Shape(Mix(Surface, Danger, .18f), border: Line),
                    _ => card.Background
                };
                AddSpaced(transcript, card);
                cards.Add((message, card));
            }
            scroll.Post(() =>
            {
                var target = anchor == null ? null : cards.FirstOrDefault(entry => entry.Message == anchor).Card;
                scroll.ScrollTo(0, target != null ? Math.Max(0, target.Top + anchorOffset) : offset ?? Bottom());
                UpdateArrows();
            });
        }

        if (recent != null) Draw(savedPosition?.Offset);
        _ = RefreshAsync(client, new("history", chat.Key), token, result =>
        {
            runStatus = result.RunStatus;
            commandsAvailable = result.SupportsChatCommands;
            attach.Enabled = commandsAvailable;
            stop.Enabled = runStatus is not null and not "Stopping";
            UpdateSendLabel();
            status.SetTextColor(runStatus == "Working" ? Accent : runStatus == null ? Muted : Amber);
            status.Text = runStatus == null ? "Ready" : string.IsNullOrWhiteSpace(result.Activity)
                ? $"● {runStatus}" : $"● {runStatus} · {result.Activity}";
            queue(result.Queue);
            var messages = result.Messages ?? [];
            if (recent != null && recent.SequenceEqual(messages)) return;
            var offset = recent == null ? savedPosition?.Offset :
                transcript.Height - scroll.ScrollY - scroll.Height > Dp(70) ? scroll.ScrollY : (int?)null;
            if (recent != null && older.Count > 0 && messages.Count > 0)
                older.AddRange(recent.Where(message => message.Time < messages[0].Time && !older.Contains(message)));
            if (older.Count == 0 && !loadingOlder) earlier = result.Earlier;
            recent = messages;
            _chatPreview = (chat.Key, messages.TakeLast(12).ToArray());
            Draw(offset);
        }, status, TimeSpan.FromSeconds(2));
        more.Click += (_, _) =>
        {
            var menu = new PopupMenu(this, more);
            var items = menu.Menu!;
            items.Add(0, 1, 0, "Goals and tasks")!.SetEnabled(commandsAvailable);
            items.Add(0, 2, 1, showThinking ? "Hide thinking" : "Show thinking");
            items.Add(0, 3, 2, showTools ? "Hide tool calls" : "Show tool calls");
            items.Add(0, 4, 3, "Slash commands");
            items.Add(0, 5, 4, "Response settings")!.SetEnabled(commandsAvailable);
            items.Add(0, 6, 5, "Manage chat")!.SetEnabled(commandsAvailable);
            menu.MenuItemClick += (_, item) =>
            {
                switch (item.Item!.ItemId)
                {
                    case 1: _ = SubmitChatCommandAsync(client, chat, "/goal", null, Guid.NewGuid(), send, status, token, ResetHistory); break;
                    case 2: showThinking = !showThinking; _preferences.Edit()!.PutBoolean("chat-show-thinking", showThinking)!.Apply(); Draw(scroll.ScrollY); break;
                    case 3: showTools = !showTools; _preferences.Edit()!.PutBoolean("chat-show-tools", showTools)!.Apply(); Draw(scroll.ScrollY); break;
                    case 4: ShowCommandHelp(); break;
                    case 5: _ = ShowResponseSettingsAsync(client, chat.Key, status, token); break;
                    case 6: ShowChatManagement(client, chat, status, token, () =>
                    {
                        if (_selected?.Key == chat.Key && _chats.FirstOrDefault(item => item.Key == chat.Key) is { } updated)
                            OpenChat(updated);
                        else { _selected = null; Show(Tab.Chats); }
                    }); break;
                }
            };
            menu.Show();
        };
        void ResetHistory()
        {
            historyVersion++;
            older.Clear();
            earlier = null;
            recent = null;
            images.Clear();
            _historyPositions.Remove(chat.Key);
            if (_chatPreview?.Key == chat.Key) _chatPreview = null;
            Draw(null);
        }
        send.Click += async (_, _) =>
        {
            var text = composer.Text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                if (staged == null) return;
                text = "Please review the attachment.";
            }
            if (text.Length > 4000) { status.Text = "Keep the message under 4,000 characters."; return; }
            var upload = staged;
            var id = _pending.TryGetValue(chat.Key, out var existing) && existing.Text == text && ReferenceEquals(existing.Upload, upload)
                ? existing.Id : Guid.NewGuid();
            _pending[chat.Key] = (text, id, upload);
            if (ComposerCommands.Parse(text) is { } command)
            {
                if (!commandsAvailable && command.Command is not (ComposerCommand.Help or ComposerCommand.Unknown or ComposerCommand.New))
                {
                    status.Text = "Connect to the updated PC to run this command.";
                    return;
                }
                await SubmitChatCommandAsync(client, chat, text, composer, id, send, status, token, ResetHistory);
                return;
            }
            send.Enabled = false;
            HideKeyboard(composer);
            try
            {
                var response = await client.RequestAsync(new("send", chat.Key, Text: ComposerCommands.MessageText(text), MessageId: id, Upload: upload), token);
                if (token.IsCancellationRequested) return;
                if (response.Error is { } error) { status.Text = error; return; }
                _pending.Remove(chat.Key);
                if (composer.Text?.Trim() == text) composer.Text = "";
                if (upload != null && ReferenceEquals(staged, upload))
                {
                    staged = null;
                    _attachments.Remove(chat.Key);
                    chip.Visibility = ViewStates.Gone;
                }
                status.Text = "Sent to your PC";
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) status.Text = "Could not confirm delivery. Tap Send again to retry.";
            }
            finally { send.Enabled = true; }
        };
        stop.Click += async (_, _) =>
        {
            stop.Enabled = false;
            try
            {
                var response = await client.RequestAsync(new("stop", chat.Key), token);
                if (!token.IsCancellationRequested) status.Text = response.Error ?? "Stop requested";
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) status.Text = "Could not reach your PC.";
            }
        };
    }

    private void ShowScreen(CompanionClient client, CancellationToken token)
    {
        _body.SetPadding(0, 0, 0, 0);
        var layer = new FrameLayout(this);
        var content = Column();
        layer.AddView(content, new FrameLayout.LayoutParams(-1, -1));
        _body.AddView(layer, new LinearLayout.LayoutParams(-1, 0, 1));
        var status = Label("Connecting to the display…", 13, Muted);
        status.SetPadding(Dp(12), Dp(2), Dp(12), Dp(4));
        status.TextChanged += (_, _) => status.Visibility = string.IsNullOrEmpty(status.Text) ? ViewStates.Gone : ViewStates.Visible;
        var select = ActionButton("Display ▾");
        select.ContentDescription = "Choose display";
        select.Click += (_, _) =>
        {
            if (_phoneGuide != null) { status.Text = "End Guide Me before switching displays."; return; }
            var machines = _machines.ToArray();
            if (machines.Length == 0) { status.Text = "Open a VM on the PC first."; return; }
            var dialog = Dialog();
            dialog.SetTitle("Choose display");
            var showChat = _selected != null;
            var options = machines.Select(machine => machine.Name).ToList();
            if (showChat) options.Add("Selected chat’s display");
            var displayedMachine = _lastScreen?.Machine ?? _mainDisplay;
            var selectedDisplay = !_useMainDisplay && showChat ? machines.Length : Array.FindIndex(machines, machine => machine.Id == displayedMachine);
            dialog.SetSingleChoiceItems(options.ToArray(), selectedDisplay, (sender, item) =>
                {
                    (sender as AlertDialog)?.Dismiss();
                    _useMainDisplay = item.Which < machines.Length;
                    if (_useMainDisplay) _mainDisplay = machines[item.Which].Id;
                    Show(Tab.Screen);
                });
            dialog.Show();
        };
        var actions = new LinearLayout(this);
        actions.AddView(select, new LinearLayout.LayoutParams(0, Dp(44), 1) { RightMargin = Dp(6) });
        var bar = new LinearLayout(this);
        bar.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
        bar.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        bar.AddView(actions, new LinearLayout.LayoutParams(0, -2, 1));
        var fold = ActionButton("");
        fold.SetPadding(0, 0, 0, 0);
        bar.AddView(fold, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(6) });
        var barSpace = new View(this);
        content.AddView(barSpace, new LinearLayout.LayoutParams(-1, Dp(52)));
        var barLayout = new FrameLayout.LayoutParams(-1, -2, GravityFlags.Top | GravityFlags.Right);
        layer.AddView(bar, barLayout);
        content.AddView(status);
        var viewer = new VpsTouchpadView(this) { InControl = false, ContentDescription = "VM desktop, read only" };
        var control = new ScreenControl(this, client, viewer, status, actions, token);
        _screen = viewer;
        SetMascotAnchor(viewer, token);
        var helperControls = Column();
        helperControls.SetPadding(Dp(8), 0, Dp(8), 0);
        var helper = token.IsCancellationRequested || _helperMode == HelperMode.Off ? null : new ScreenHelper(this, client, viewer, helperControls, token);
        if (helper != null) content.AddView(helperControls);
        content.AddView(viewer, new LinearLayout.LayoutParams(-1, 0, 1));
        AddScreenChat(layer, client, _selected, token);
        var expanded = _screenControlsExpanded || _phoneGuide != null;
        SetControls();
        fold.Click += (_, _) =>
        {
            expanded = _screenControlsExpanded = !expanded;
            _preferences.Edit()!.PutBoolean("screen-controls-expanded", expanded)!.Apply();
            SetControls();
        };
        if (token.IsCancellationRequested)
        {
            var chat = _useMainDisplay ? null : _selected;
            var machine = chat?.Key.MachineId ?? _mainDisplay ?? _machines.FirstOrDefault(item => item.State == "Running")?.Id;
            if (_lastScreen is { } frame && frame.Chat == chat?.Key && frame.Machine == machine)
            {
                using var options = new BitmapFactory.Options { InSampleSize = 2 };
                if (BitmapFactory.DecodeByteArray(frame.Jpeg, 0, frame.Jpeg.Length, options) is { } bitmap)
                {
                    viewer.SetPicture(bitmap, bitmap.Width, bitmap.Height);
                    status.Text = "";
                }
            }
            return;
        }
        _ = ViewScreenAsync(client, viewer, status, control, helper, token);

        void SetControls()
        {
            actions.Visibility = helperControls.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
            barSpace.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
            barLayout.Width = expanded ? -1 : -2;
            bar.LayoutParameters = barLayout;
            status.SetPadding(Dp(12), Dp(2), Dp(expanded ? 12 : 60), Dp(4));
            fold.Text = expanded ? "⌃" : "⌄";
            fold.ContentDescription = expanded ? "Collapse VM controls" : "Expand VM controls";
        }
    }

    private async Task ViewScreenAsync(CompanionClient client, VpsTouchpadView viewer, TextView status,
        ScreenControl control, ScreenHelper? helper, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var overview = await client.RequestAsync(new("overview"), token);
                    if (token.IsCancellationRequested) return;
                    if (overview.Error is { } error) throw new InvalidOperationException(error);
                    ApplyOverview(client, overview);
                    _connection.Text = $"{_pcName ?? "Paired PC"} · {(client.DirectRemote ? "Direct remote" : "Connected")}";
                    var target = _useMainDisplay ? null : _selected;
                    var machine = target?.Key.MachineId ?? _mainDisplay ?? _machines.FirstOrDefault(item => item.State == "Running")?.Id;
                    if (machine == null) throw new InvalidOperationException("Open a VM on the PC first.");
                    await foreach (var jpeg in client.FramesAsync(new("screen", target?.Key, machine, Value: CompanionPointer.Mode), token))
                    {
                        if (CompanionPointer.IsPacket(jpeg))
                        {
                            var pointer = CompanionPointer.Decode(jpeg);
                            viewer.SetAiPointer(pointer.X, pointer.Y, pointer.ClickX, pointer.ClickY, pointer.ClickId);
                            continue;
                        }
                        var bitmap = await Task.Run(() => BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length), token);
                        if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
                        if (bitmap == null) throw new InvalidDataException("The VM returned an unreadable frame.");
                        _lastScreen = (target?.Key, machine, jpeg);
                        control.Width = bitmap.Width;
                        control.Height = bitmap.Height;
                        viewer.SetPicture(bitmap, bitmap.Width, bitmap.Height);
                        control.SetDisplay(target?.Key, machine, overview.SupportsScreenControl);
                        helper?.SetDisplay(target?.Key, machine, overview.SupportsHelper);
                    }
                }
                catch (Exception ex) when (IsConnectionFailure(ex) || ex is InvalidOperationException)
                {
                    if (token.IsCancellationRequested) return;
                    control.Disconnect();
                    helper?.Disconnect();
                    viewer.ClearPicture();
                    _connection.Text = $"{_pcName ?? "Paired PC"} · Offline";
                    status.Text = ConnectionProblem(ex, "Connection lost. Reconnecting…");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(CompanionClient client, CompanionRequest request, CancellationToken token,
        Action<CompanionReply> update, TextView status, TimeSpan interval)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await client.RequestAsync(request, token);
                    if (token.IsCancellationRequested) return;
                    if (result.Error is { } error) status.Text = error;
                    else
                    {
                        _connection.Text = $"{_pcName ?? "Paired PC"} · {(client.DirectRemote ? "Direct remote" : "Connected")}";
                        if (request.Action == "overview")
                        {
                            ApplyOverview(client, result);
                            status.Text = _tab == Tab.Settings ? $"Paired with {_pcName ?? "your PC"}" : "";
                        }
                        update(result);
                    }
                }
                catch (Exception ex) when (IsConnectionFailure(ex))
                {
                    if (token.IsCancellationRequested) return;
                    status.Text = ConnectionProblem(ex, "PC unavailable. Check that PersonaBot is running and phone access is enabled.");
                    _connection.Text = $"{_pcName ?? "Paired PC"} · Offline";
                }
                await Task.Delay(interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is IOException or InvalidDataException or SocketException or OperationCanceledException or AuthenticationException or JsonException or HttpRequestException;

    private static string ConnectionProblem(Exception ex, string fallback) => ex switch
    {
        CompanionConnectionException or InvalidOperationException => ex.Message,
        AuthenticationException => "The connection did not match the paired PC’s identity.",
        _ => fallback
    };

    private static string RemoteStatus(CompanionClient client) =>
        client.DirectRemote ? "Direct remote connection" : client.HasDirectory ? "Remote address lookup enabled" : "Remote access is off";

    private void UpdateDirectory(CompanionClient client, CompanionDirectoryAccess? directory)
    {
        client.SetDirectory(directory);
        if (_savedDirectory == directory) return;
        try
        {
            var edit = _preferences.Edit()!;
            if (directory == null) edit.Remove("directory");
            else edit.PutString("directory", _vault.Protect(JsonSerializer.Serialize(directory)));
            if (edit.Commit()) _savedDirectory = directory;
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException)
        {
            global::Android.Util.Log.Warn("PersonaBot", "Could not save remote address lookup settings.");
        }
    }

    private void HideKeyboard(View field)
    {
        if (GetSystemService(InputMethodService) is InputMethodManager input)
            input.HideSoftInputFromWindow(field.WindowToken, HideSoftInputFlags.None);
    }

    private bool KeyboardCovers(View root)
    {
        using var frame = new Rect();
        root.GetWindowVisibleDisplayFrame(frame);
        return root.RootView is { } full && full.Height - frame.Bottom > Dp(120);
    }

    private int Dp(float value) => (int)(value * (Resources?.DisplayMetrics?.Density ?? 1) + .5f);
    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };
    private LinearLayout ScrollBody()
    {
        var nested = Column();
        var scroll = new ScrollView(this);
        scroll.AddView(nested);
        _body.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        return nested;
    }

    private TextView Label(string value, float size, Color? colour = null, bool bold = false, bool selectable = false)
    {
        var view = new TextView(this) { Text = value, TextSize = size };
        view.SetTextColor(colour ?? Ink);
        if (bold) view.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        if (selectable) view.SetTextIsSelectable(true);
        view.SetPadding(0, Dp(2), 0, Dp(2));
        return view;
    }

    private Button ActionButton(string text, bool primary = false)
    {
        var button = new Button(this) { Text = text, TextSize = 14 };
        button.SetAllCaps(false);
        PaintButton(button, primary);
        button.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        button.SetPadding(Dp(12), 0, Dp(12), 0);
        return button;
    }

    private Button AddChatArrow(FrameLayout transcript, bool previous)
    {
        var button = ActionButton(previous ? "⌃" : "⌄");
        var description = previous ? "Previous message you sent" : "Next message you sent or latest reply";
        button.ContentDescription = $"{description}. Hold to jump to the {(previous ? "start" : "end")}.";
        button.TooltipText = button.ContentDescription;
        button.SetPadding(0, 0, 0, 0);
        button.TextSize = 20;
        button.Elevation = Dp(2);
        var background = Shape(Raised, Line);
        background.SetCornerRadius(Dp(22));
        button.Background = background;
        button.Visibility = ViewStates.Gone;
        transcript.AddView(button, new FrameLayout.LayoutParams(Dp(44), Dp(44),
            GravityFlags.Right | (previous ? GravityFlags.Top : GravityFlags.Bottom))
        {
            RightMargin = Dp(8), TopMargin = Dp(8), BottomMargin = Dp(8)
        });
        return button;
    }

    private void PaintButton(Button button, bool primary)
    {
        button.Background = Shape(primary ? Accent : Raised, primary ? Accent : Line);
        button.SetTextColor(primary ? OnAccent : Ink);
    }

    private EditText Field(string hint, string initial)
    {
        var field = new EditText(this) { Hint = hint, Text = initial, TextSize = 16 };
        field.SetTextColor(Ink);
        field.SetHintTextColor(Muted);
        field.Background = Shape(Canvas, Line);
        field.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        return field;
    }

    private LinearLayout Card(params View[] children)
    {
        var card = Column();
        card.Background = Shape(Surface, Line);
        card.SetPadding(Dp(13), Dp(9), Dp(13), Dp(9));
        foreach (var item in children) AddSpaced(card, item, 4);
        return card;
    }

    private void AddSpaced(LinearLayout parent, View child, int margin = 8) =>
        parent.AddView(child, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(margin) });

    private GradientDrawable Shape(Color fill, Color border)
    {
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadius(Dp(10));
        shape.SetStroke(Dp(1), border);
        return shape;
    }

    private Color PersonaColour(string value)
    {
        try { return _theme.Light ? Mix(Color.ParseColor(value), Ink, .48f) : Color.ParseColor(value); }
        catch (Java.Lang.IllegalArgumentException) { return Accent; }
    }
}
