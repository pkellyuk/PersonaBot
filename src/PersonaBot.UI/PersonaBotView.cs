using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The whole PersonaBot interface as one control: the setup wizard, then the guest desktop and the
/// testing chat. A Windows <c>MainWindow</c> or an Android activity hosts it and supplies the
/// platform (its Linux guest). The host asks <see cref="ShutdownAsync"/> before closing.
/// </summary>
public sealed partial class PersonaBotView : UserControl
{
    private readonly IPersonaBotPlatform _platform;
    private readonly bool _preview;
    private Settings _settings = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private IGuestRuntime? _vm;
    private GuestComputer? _computer;
    private GuestComputer? _humanComputer;
    private GuestTools? _tools;
    private TestingChat? _chat;
    private readonly TextBlock _status = new() { Text = Loc.Text("Let's set up your testing computer"), Foreground = Brush("#F3F7FF"), TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _error = new() { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
    private readonly DesktopSurface _screen = new();
    private byte[]? _frozenDisplayPixels;
    private GuestDisplayFrame? _frozenDisplayFrame;
    private readonly StackPanel _messages = new() { Spacing = 8, Margin = new Thickness(12) };
    private readonly TextBox _prompt = new() { PlaceholderText = DefaultPromptPlaceholder, AcceptsReturn = false, MinHeight = 52, MaxHeight = 180, TextWrapping = TextWrapping.Wrap, Background = Brush("#182235"), BorderThickness = new Thickness(0), Padding = new Thickness(12), FontSize = 14 };
    private readonly Button _send = UiKit.TextButton(Loc.Text("Send"), ButtonKind.Primary, UiIcons.Send, filledIcon: true, enabled: false);
    private readonly Button _stop = UiKit.TextButton(Loc.Text("Stop"), ButtonKind.Danger, UiIcons.Stop, filledIcon: true, enabled: false);
    private ScrollViewer? _scroll;
    private int _wizardPage;
    private StackPanel? _wizardForm;
    private Control? _workspace;
    private bool _closing;
    private bool _booting;
    private bool _started;
    private readonly ComboBox _provider = new() { ItemsSource = new[] { "OpenAI-compatible", "OpenAI Responses" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _url = new();
    private readonly TextBox _model = new() { PlaceholderText = Loc.Text("Your vision-capable model ID") };
    private readonly TextBox _wizardThinkingLevels = new() { PlaceholderText = Loc.Text("e.g. none,high,max") };
    private readonly TextBox _apiKey = new() { PasswordChar = '●' };
    private readonly NumericUpDown _turnLimit = new() { Minimum = 1, Maximum = 10000, Increment = 50 };

    /// <summary>Raised when the view has shut down safely and the host may close.</summary>
    public event Action? ShutdownCompleted;
    public Settings SharedSettings => _settings;

    public PersonaBotView(IPersonaBotPlatform platform, bool preview = false, string? machineId = null, bool machineTabs = false, Settings? sharedSettings = null)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        System.Diagnostics.Trace.WriteLine($"PersonaBotView ctor enter: preview={preview}, machine={machineId ?? "(default)"}, machineTabs={machineTabs}, sharedSettings={sharedSettings != null}");
        _preview = preview;
        _nextMachineId = machineId;
        _machineTabs = machineTabs;
        Background = Brush("#0B1020");
        Foreground = Brush("#F3F7FF");
        Resources["BgPrimaryBrush"] = Background;
        Resources["BorderPrimaryBrush"] = Brush("#2A3853");
        Resources["AccentPrimaryBrush"] = Brush("#4F8CFF");
        _apiKey.PlaceholderText = platform.ApiKeyHint;
        try
        {
            // Machine tabs share one settings object (VmWorkspace), so one tab's save never undoes another's change.
            _settings = sharedSettings ?? Settings.Load();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"PersonaBotView ctor: settings could not be read: {ex.Message}");
            _error.Text = Loc.Format("Settings could not be read: {0}", ex.Message);
        }
        if (preview)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView ctor: preview mode, using placeholder settings");
            _settings = new Settings { Model = "preview-unused", SetupComplete = true };
        }
        var initialProvider = !_settings.SetupComplete && string.IsNullOrWhiteSpace(_settings.Model)
            && string.IsNullOrWhiteSpace(_settings.ProtectedApiKey) && _settings.BaseUrl == Settings.DefaultBaseUrl
            && _settings.ProviderType == "openai-compatible" ? platform.InitialSetupProvider : null;
        _url.Text = initialProvider?.BaseUrl ?? _settings.BaseUrl;
        _model.Text = initialProvider?.Model ?? _settings.Model;
        _wizardThinkingLevels.Text = string.Join(", ", initialProvider?.ThinkingLevels ?? _settings.ConfiguredThinkingLevels ?? []);
        _turnLimit.Value = _settings.MaxModelTurns;
        _provider.SelectedIndex = (initialProvider?.ProviderType ?? _settings.ProviderType) == "openai-responses" ? 1 : 0;
        _send.Click += async (_, _) => await SendAsync();
        _stop.Click += (_, _) => StopCurrentRun();
        InitializeQueue();
        InitializeAttachments();
        InitializeFileTransfer();
        InitializeAssist();
        InitializeComposerCommands();
        _screen.HelperMiddleClick = point =>
        {
            if (Mascot.HelperBotMode.Current != Mascot.HelperBotMode.Helpful || _preview || _vm == null || _closing) return false;
            HelperLookRequested?.Invoke(point); return true;
        };
        InitializeTags();
        AttachedToVisualTree += async (_, _) =>
        {
            if (_started)
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.AttachedToVisualTree: already started, nothing to do");
                return;
            }
            _started = true;
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.AttachedToVisualTree: first attach, setupComplete={_settings.SetupComplete}");
            if (_settings.SetupComplete)
            {
                ShowWorkspace();
                AskForPersonAccountOnce();
                if (InitialHealthCheck is { } healthCheck)
                {
                    InitialHealthCheck = null;
                    ScheduleHealthCheck(healthCheck);
                }
                else
                {
                    _bootTask = BootAsync();
                    await _bootTask;
                }
            }
            else
            {
                ShowWizard();
            }
            System.Diagnostics.Trace.WriteLine("PersonaBotView.AttachedToVisualTree: start-up handled");
        };
        System.Diagnostics.Trace.WriteLine($"PersonaBotView ctor exit: setupComplete={_settings.SetupComplete}, provider={_settings.ProviderType}");
    }

    /// <summary>True while a shutdown is under way or done; hosts use it to ignore repeated close requests.</summary>
    public bool IsClosing => _closing;

    private static SolidColorBrush Brush(string color) => UiAppearance.Brush(color);
    private static TextBlock Label(string text) => new() { Text = text, FontSize = 14, Margin = new Thickness(0, 8, 0, 3), Foreground = Brush(UiKit.Text) };
    /// <summary>A text button in one of the app's looks (Secondary unless said), running <paramref name="action"/> when clicked.</summary>
    private static Button Button(string text, Action action, ButtonKind kind = ButtonKind.Secondary, string? icon = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(action);
        var button = UiKit.TextButton(text, kind, icon);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>A quiet icon-only button (its tip says what it does), running <paramref name="action"/> when clicked.</summary>
    private static Button IconAction(string icon, string tip, Action action, bool small = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        ArgumentException.ThrowIfNullOrWhiteSpace(tip);
        ArgumentNullException.ThrowIfNull(action);
        var button = UiKit.IconButton(icon, tip, small);
        button.Click += (_, _) => action();
        return button;
    }

    private void ShowWizard()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWizard enter: page={_wizardPage}, compact={_platform.PreferCompactLayout}");
        _wizardForm?.Children.Clear();
        // The margin is the page's padding; it sits inside the scrolled content so the last line and the
        // buttons can always scroll fully into view.
        var form = new StackPanel
        {
            MaxWidth = 560, Spacing = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = _platform.PreferCompactLayout ? new Thickness(16, 16, 24, 24) : new Thickness(30, 30, 30, 40)
        };
        _wizardForm = form;
        form.Children.Add(BrandMarks.Logo(480));
        var build = BrandMarks.BuildLabel(12);
        build.HorizontalAlignment = HorizontalAlignment.Right;
        build.Margin = new Thickness(0, -10, 0, 0);
        form.Children.Add(build);
        form.Children.Add(new TextBlock { Text = _wizardPage switch { 0 => Loc.Format("{0}.", Brand.Tagline), 1 => Loc.Text("Your own account on its Linux computers."), _ => Loc.Text("Your own separate Linux computer.") }, FontSize = 22, TextWrapping = TextWrapping.Wrap });
        if (_wizardPage == 0)
        {
            form.Children.Add(Label(Loc.Text("1 / 3 · Connect your AI provider")));
            form.Children.Add(RecommendedProvidersPanel(_provider, _url, _model, _apiKey, _wizardThinkingLevels));
            form.Children.Add(Label(Loc.Text("Or any provider")));
            form.Children.Add(_provider); form.Children.Add(Label(Loc.Text("API base URL"))); form.Children.Add(_url);
            form.Children.Add(Label(Loc.Text("Vision-capable model"))); form.Children.Add(_model);
            form.Children.Add(Label(Loc.Text("Thinking levels"))); form.Children.Add(_wizardThinkingLevels);
            form.Children.Add(Label(Loc.Text("API key"))); form.Children.Add(_apiKey);
            form.Children.Add(Label(Loc.Text("Model turns per instruction"))); form.Children.Add(_turnLimit);
            form.Children.Add(new TextBlock { Text = Loc.Format("PersonaBot calls your provider from {0}. Screenshots and tool results are sent to that provider; all agent actions stay inside Linux. Provider usage is billed by your provider.", _platform.HostName), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
            form.Children.Add(Button(Loc.Text("Continue →"), () =>
            {
                try { Settings.ParseThinkingLevels(_wizardThinkingLevels.Text); }
                catch (ArgumentException ex) { _error.Text = ex.Message; return; }
                _wizardPage = 1; _error.Text = ""; Content = null; ShowWizard();
            }, ButtonKind.Primary));
        }
        else if (_wizardPage == 1)
        {
            form.Children.Add(Label(Loc.Text("2 / 3 · You")));
            form.Children.Add(BuildPersonAccountForm(changing: false));
            var you = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            you.Children.Add(Button(Loc.Text("← Provider"), () => { System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWizard: back to provider page clicked"); _wizardPage = 0; _error.Text = ""; Content = null; ShowWizard(); }));
            you.Children.Add(Button(Loc.Text("Continue →"), () =>
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWizard: account page Continue clicked");
                try
                {
                    // Saved now, so the machine made on the next page runs its desktop as this account.
                    SavePersonAccountFromForm();
                    _wizardPage = 2; _error.Text = ""; Content = null; ShowWizard();
                }
                catch (ArgumentException ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.ShowWizard: account form refused: {ex.Message}"); _error.Text = ex.Message; }
            }, ButtonKind.Primary));
            form.Children.Add(you);
        }
        else
        {
            form.Children.Add(Label(Loc.Text("3 / 3 · Linux computer")));
            form.Children.Add(LinuxComputerChoice());
            form.Children.Add(Label(Loc.Text("Virtual machine")));
            form.Children.Add(_platform.CreateMachineSettings(_settings));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            buttons.Children.Add(Button(Loc.Text("← You"), () => { System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWizard: back to account page clicked"); _wizardPage = 1; _error.Text = ""; Content = null; ShowWizard(); }));
            buttons.Children.Add(Button(Loc.Text("Let's go →"), async () =>
            {
                System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWizard: Let's go clicked, provider index={_provider.SelectedIndex}, new key entered={!string.IsNullOrEmpty(_apiKey.Text)}");
                try
                {
                    _settings.ProviderType = _provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
                    _settings.MaxModelTurns = (int)(_turnLimit.Value ?? 300);
                    _settings.SetProviderEndpoint(_url.Text, _apiKey.Text);
                    _settings.Model = _model.Text?.Trim() ?? "";
                    _settings.SetThinkingLevels(_wizardThinkingLevels.Text);
                    _platform.ApplyMachineSettings(_settings);
                    ApplyWizardVmFolder();
                    _settings.Validate();
                    _settings.Save();
                    // After the save, so the machine check sees the QEMU path just chosen.
                    ApplyWizardMachine();
                    System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWizard: settings saved, showing the workspace and booting");
                    Content = null;
                    ShowWorkspace();
                    _bootTask = BootAsync();
                    await _bootTask;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"PersonaBotView.ShowWizard: setup refused: {ex.Message}");
                    _error.Text = ex.Message;
                }
            }, ButtonKind.Primary));
            form.Children.Add(buttons);
        }
        form.Children.Add(_error);
        // Text wraps to the width; the extra right padding keeps it clear of the scroll bar.
        Content = new ScrollViewer
        {
            Content = form,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWizard exit: page={_wizardPage}, fields={form.Children.Count}");
    }

    private void SetStatus(string text) => Dispatcher.UIThread.Post(() => { _status.Text = text; UpdateSplash(); });

    private async Task BootAsync()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync enter: preview={_preview}, machineTabs={_machineTabs}, requested machine={_nextMachineId ?? "(default)"}");
        _startupCancellation?.Dispose();
        _startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var startupToken = _startupCancellation.Token;
        _startupError = null;
        _rescueResult = null;
        _booting = true;
        UpdateVmButtons(); // nothing to start or stop while it boots
        try
        {
            _settings.Validate();
            _platform.ValidateMachine(_settings);
            _machine = MachineToBoot();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: machine {_machine.Id} ('{_machine.Name}') chosen");
            if (!_preview)
            {
                // The chosen bot and its chats show at once, while the machine boots, not only after it: until then
                // the view held its placeholder (the first built-in, Website Tester) and an empty chat list.
                if (_machineTabs)
                {
                    _personas ??= new PersonaStore(_machine.Id);
                    _persona = _personas.Active;
                    _chatStore = OpenChatStore(_persona);
                    RefreshChatList();
                }
                else
                {
                    // The chat store opens after the saved session loads (it may import it), in InitializeChatList.
                    _personas ??= new PersonaStore();
                    _persona = _personas.Active;
                }
                UpdatePersonaButton();
                System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: {_persona.Id} on {_machine.Id} before booting");
                _savedSession = LoadVmSession();
                if (_forceColdHealthBoot && _savedSession?.SnapshotTag != null)
                {
                    _savedSession.SnapshotTag = null;
                    SaveVmSession(_savedSession);
                }
                _forceColdHealthBoot = false;
                System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: saved session={_savedSession != null}, snapshot={_savedSession?.SnapshotTag ?? "(none)"}; acquiring the machine lease");
                _machineLease = MachineLease.Acquire(_machine.Folder);
            }
            _frozen = false; _pauseReady = false;
            if (_platform.CannotRun(_machine) is { } cannot)
            {
                System.Diagnostics.Trace.TraceWarning($"PersonaBotView.BootAsync: machine {_machine.Id} cannot run: {cannot}");
                throw new InvalidOperationException(cannot);
            }
            System.Diagnostics.Trace.WriteLine("PersonaBotView.BootAsync: preparing the platform");
            var machineSettings = _preview ? _settings : _settings.ForMachine(_machine);
            await StartupStageAsync(Loc.Text("Preparing this computer"), TimeSpan.FromMinutes(10),
                ct => _platform.PrepareAsync(machineSettings, _machine, SetStatus, ct), startupToken);
            _vm = _platform.CreateRuntime(machineSettings, _machine);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: runtime created, screen {_vm.ScreenBounds.Width}x{_vm.ScreenBounds.Height}, checkpoints={_vm.SupportsCheckpoints}");
            _screen.GuestSize = new Avalonia.Size(_vm.ScreenBounds.Width, _vm.ScreenBounds.Height);
            _vm.DisplayReady += () => _ = RefreshScreenAsync();
            var started = _vm;
            started.Stopped += why => Dispatcher.UIThread.Post(() => _ = MachineStoppedAsync(started, why));
            SetStatus(_savedSession?.SnapshotTag != null && _vm.SupportsCheckpoints
                ? Loc.Text("Restoring your saved desktop… loading its memory can take a few minutes.")
                : Loc.Text("Booting your Linux testing computer…"));
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: starting the guest, restoring snapshot={_savedSession?.SnapshotTag != null && _vm.SupportsCheckpoints}");
            await _vm.StartAsync(machineSettings, startupToken, _savedSession);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: guest started, restored={_vm.Restored}; running after-start steps");
            await StartupStageAsync(Loc.Text("Checking the desktop"), TimeSpan.FromMinutes(2),
                ct => _platform.AfterStartAsync(_vm, machineSettings, SetStatus, ct), startupToken);
            _personAccountRuntime = started;
            System.Diagnostics.Trace.WriteLine("PersonaBotView.BootAsync: applying the person's account");
            await StartupStageAsync(Loc.Text("Checking your Linux account"), TimeSpan.FromSeconds(30), ApplyPersonAccountAsync, startupToken);
            // The desktop may have come up at another size than asked (a mode the guest's display lacks).
            _screen.GuestSize = new Avalonia.Size(_vm.ScreenBounds.Width, _vm.ScreenBounds.Height);
            _computer = new GuestComputer(_vm);
            _humanComputer = new GuestComputer(_vm);
            _tools = new GuestTools(_computer, _vm.Shell, _vm.TextRecognizer, CreateTaskListStore(),
                enableGoals: !_preview, chatAlert: !_preview && _platform.SupportsDetachedChat ? AlertChatAsync : null,
                showMiniBrowser: !_preview && _platform.SupportsDetachedChat ? OpenMiniBrowserAsync : null);
            // A bot's cu_mark shapes are drawn over the person's view, never in the guest.
            _tools.Tagger = _platform.ScreenTagger;
            _tools.NumberedDecoder = GuestTools.ThumbnailsOnly ? null : NumberedTargetDecoder.ForLocalProvider(_settings);
            // The calendar tool: the bots' bookings are the Calendar window's, which refreshes when a bot changes one.
            _tools.CalendarSource = () => Calendar;
            _tools.PersonaSource = () => _personas;
            if (!_preview && _personas is { } memoryPersonas)
            {
                var memoryMachine = _machineTabs ? _machine.Id : null;
                _tools.EnableChatMemory(() => memoryPersonas.All.ToDictionary(persona =>
                    memoryMachine == null ? persona.ProjectId : MachineSessions.ProjectId(memoryMachine, persona)),
                    () => Dispatcher.UIThread.Post(RefreshChatList));
            }
            // A bot working in the background books as itself, not as the bot on screen.
            _tools.PersonaForChat = chat => _background.FirstOrDefault(r => r.ChatId == chat)?.Persona.Id ?? _persona.Id;
            _tools.CalendarChanged += () => Dispatcher.UIThread.Post(() =>
            {
                if (_calendarOverviewOpen && _calendarWindow?.IsOpen == true) ShowCalendarPanel();
            });
            _tools.PersonHasControl = BotsMustNotTouch;
            // What the open bot's AI is doing off the desktop, for the bot on screen to act out.
            _tools.ToolStarted += (tool, chat) => Dispatcher.UIThread.Post(() => NoteToolStarted(tool, chat));
            _tools.InputRefused += chat => Dispatcher.UIThread.Post(() => NoteInputRefused(chat));
            _tools.ControlTakenBack += (reason, chat) => Dispatcher.UIThread.Post(() => NoteControlTakenBack(reason, chat));
            _screen.AnnotatingChanged -= OnAnnotatingChanged;
            _screen.AnnotatingChanged += OnAnnotatingChanged;
            _tools.MarksChanged += (marks, replace) => Dispatcher.UIThread.Post(() => { if (_botScreen == null && !_holdingChatScreen) _screen.ShowAiMarks(marks, replace); });
            ConnectBotScreens(_tools);
            // cu_snapshot and cu_record save to the timeline under the desktop.
            InitializeRecordings(_tools);
            // The main display's pointer and clicks aren't drawn over a bot's own screen (ConnectBotScreens draws that screen's).
            var mainPointerScreen = _vm;
            _computer.PointerMoved += point => TrackCompanionPointer(mainPointerScreen, point, click: false);
            _computer.PointerClicked += point => TrackCompanionPointer(mainPointerScreen, point, click: true);
            _computer.PointerMoved += point => Dispatcher.UIThread.Post(() =>
            {
                if (_frozen || _botScreen != null || _holdingChatScreen) return;
                _screen.SetAiPointer(point);
                NoteAiAction("move", point);
            });
            _computer.PointerClicked += point => Dispatcher.UIThread.Post(() =>
            {
                if (_botScreen != null || _holdingChatScreen) return;
                _screen.ShowClick(point, ai: true);
                NoteAiAction("click", point);
            });
            _tools.InputUsed += OnBotInput;
            _humanComputer.PointerClicked += point => Dispatcher.UIThread.Post(() => _screen.ShowClick(point, ai: false));
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: tools wired (screen {_vm.ScreenBounds.Width}x{_vm.ScreenBounds.Height}); opening chats");
            InitializeChatList();
            _chat = NewTestingChat();
            TrackContextUsage(_chat);
            TrackActivity(_chat);
            RefreshTaskList();
            RefreshGoalBar();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: chat {_chatStore?.ActiveId} ready; restoring the session");
            await RestoreSessionAsync();
            _transcriptRestored = true;
            _ = RefreshSkillsAsync("the machine started", backup: false);
            _pause.IsEnabled = _freeze.IsEnabled = true; UpdateTagsButton(); UpdateToolbarLooks();
            _settings.SetupComplete = true;
            if (!_preview)
            {
                _settings.Save();
            }
            UpdateSendEnabled();
            SetStatus(Loc.Format("Ready · {0} · {1}{2}", _machine.Name, _platform.MachineSummary(_vm), (_preview ? Loc.Text(" · Preview (AI disabled)") : "")));
            AddMessage("PersonaBot", _preview ? Loc.Text("Desktop preview: no provider calls are made. Close and reopen normally to configure your AI provider.") : _savedSession != null ? (_vm.Restored
                ? Loc.Text("Your desktop and chat are restored. Send a message when you're ready to continue.")
                : CurrentProfile.AccountStyle == GuestAccountStyle.Android
                    ? Loc.Text("Your chat is restored. Android started afresh; installed apps and files remain on this computer's disk. Send a message when you're ready to continue.")
                    : Loc.Text("Your chat is restored. The Linux desktop started afresh, so earlier browser tabs are closed; files in the guest's home folder remain. Send a message when you're ready to continue.")) : Greeting());
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync: ready on {_machine.Id}, restored={_vm.Restored}, savedSession={_savedSession != null}");
            if (_vm.StartupWarning is { } warning)
            {
                AddMessage("Startup needs attention", warning);
                SetStatus(Loc.Format("Desktop ready: {0}", warning));
            }
            StartClipboard();
            InitializeBookings();
            // The chat that opens with the machine shows its own screen, or the holding screen until that starts.
            ShowCurrentChatScreen();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.BootAsync: cancelled because the view is closing");
        }
        catch (Exception ex)
        {
            _startupError = ex is OperationCanceledException ? Loc.Text("Startup was cancelled. You can retry or inspect the disk with Rescue.") : ex.Message;
            System.Diagnostics.Trace.TraceError($"PersonaBotView.BootAsync: boot failed on {_machine?.Id}: {ex}");
            SetStatus(Loc.Format("Startup needs attention: {0}", _startupError));
            AddMessage("Setup", ex.Message);
            var failedVm = _vm;
            _vm = null; _computer = null; _humanComputer = null;
            _tools?.Dispose(); _tools = null;
            _chat?.Dispose(); _chat = null;
            try
            {
                if (failedVm != null) await failedVm.DisposeAsync();
            }
            catch (Exception cleanupError)
            {
                System.Diagnostics.Trace.TraceError("Startup cleanup failed: " + cleanupError);
                _startupError += Loc.Format(" Cleanup could not complete: {0}", cleanupError.Message);
            }
            finally { _machineLease?.Dispose(); _machineLease = null; }
        }
        finally
        {
            _booting = false;
            UpdateVmButtons();
            UpdateToolbarLooks();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BootAsync exit: running={_vm != null}, lease held={_machineLease != null}");
        }
    }

    /// <summary>The running VM's main display for the opt-in Android screen prototype.</summary>
    public IGuestDisplayStream? AndroidPreviewDisplay => !_booting && !_closing && !_vmChanging ? _vm as IGuestDisplayStream : null;

    private async Task RefreshScreenAsync()
    {
        var vm = _vm;
        if (vm == null)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.RefreshScreenAsync: no machine, no feed to start");
            return;
        }
        if (_holdingChatScreen)
        {
            // Nothing streams under the holding screen: leaving it starts the feed of whatever replaces it.
            System.Diagnostics.Trace.WriteLine("PersonaBotView.RefreshScreenAsync: the holding screen is on show, no feed to start");
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.RefreshScreenAsync enter: source={(_botScreen == null ? "main display" : "a bot's screen")}, frozen={_frozen}");
        // The screen on show: the machine's main display, or a bot's own (PersonaBotView.BotScreen.cs). Switching
        // cancels this feed and starts another.
        var bot = _botScreen;
        IGuestScreen source = bot ?? (IGuestScreen)vm;
        var viewToken = ViewToken();
        bool Current() => ReferenceEquals(_vm, vm) && ReferenceEquals(_botScreen, bot);
        try
        {
            if (source is IGuestDisplayStream stream)
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.RefreshScreenAsync: streaming the display");
                var metrics = new DisplayStreamMetrics();
                var lastRecording = System.Diagnostics.Stopwatch.GetTimestamp();
                await foreach (var frame in stream.StreamDisplayAsync(viewToken))
                {
                    await WaitForVisibleDisplayAsync();
                    if (!Current()) break;
                    var received = System.Diagnostics.Stopwatch.GetTimestamp();
                    var shown = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!Current()) return false;
                        if (!_frozen) { _screen.SetDisplayFrame(frame); TagLiveFrame(frame); }
                        else
                        {
                            // Keep one latest image while showing the frozen bitmap. Unfreezing an
                            // idle desktop must not wait for another guest change to catch up.
                            if (_frozenDisplayPixels?.Length != frame.Pixels.Length)
                                _frozenDisplayPixels = new byte[frame.Pixels.Length];
                            frame.Pixels.CopyTo(_frozenDisplayPixels);
                            _frozenDisplayFrame = new(frame.Width, frame.Height, _frozenDisplayPixels);
                        }
                        // Sample recordings independently; never throttle the live display.
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastRecording).TotalMilliseconds >= 500)
                        {
                            lastRecording = System.Diagnostics.Stopwatch.GetTimestamp();
                            _ = RecordFrameAsync(rawFrame: _frozen ? frame : null);
                        }
                        return !_frozen;
                    });
                    if (shown) metrics.Presented(frame.Width, frame.Height, System.Diagnostics.Stopwatch.GetElapsedTime(received));
                }
                System.Diagnostics.Trace.WriteLine($"PersonaBotView.RefreshScreenAsync exit: stream ended, still current={Current()}");
                return;
            }
            System.Diagnostics.Trace.WriteLine("PersonaBotView.RefreshScreenAsync: polling screenshots every 500 ms");
            while (!viewToken.IsCancellationRequested && Current())
            {
                await WaitForVisibleDisplayAsync();
                if (!_frozen)
                {
                    var bytes = await source.CaptureAsync(viewToken);
                    await Dispatcher.UIThread.InvokeAsync(() => { if (!_frozen && Current()) { _screen.SetFrame(bytes); TagLivePng(bytes); } });
                    _ = RecordFrameAsync(bytes);
                }
                else if (_recording is { IsStopped: false })
                {
                    // The person froze their view, but a recording follows the live desktop.
                    _ = RecordFrameAsync(await source.CaptureAsync(viewToken));
                }
                await Task.Delay(500, viewToken);
            }
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.RefreshScreenAsync exit: polling ended, still current={Current()}");
        }
        catch (OperationCanceledException)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.RefreshScreenAsync exit: feed cancelled (screen switched or view closing)");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"PersonaBotView.RefreshScreenAsync: feed failed, current={Current()}: {ex}");
            if (Current())
            {
                SetStatus(Loc.Format("Desktop feed stopped: {0}", ex.Message));
            }
        }
    }

    private void RestoreLiveDisplayFrame()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.RestoreLiveDisplayFrame: held frame={_frozenDisplayFrame != null}");
        if (_frozenDisplayFrame is { } frame) _screen.SetDisplayFrame(frame);
        _frozenDisplayFrame = null;
        _frozenDisplayPixels = null;
    }

    /// <summary>
    /// Saves the session and stops the guest. Returns false, and leaves everything running, when
    /// the save fails so the user can retry rather than lose the session.
    /// </summary>
    public async Task<bool> ShutdownAsync()
    {
        if (_closing)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.ShutdownAsync: already closing, ignoring the repeat request");
            return false;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShutdownAsync enter: booting={_booting}, run active={_run != null}, machine={_machine?.Id}, running={_vm != null}");
        _closing = true;
        _phoneControl?.Cancel();
        _pointerGesture?.Writer.TryComplete();
        _hoverTimer.Stop();
        ShowShutdownDialog();
        try
        {
            if (_healthTask is { IsCompleted: false })
            {
                _healthCancellation?.Cancel();
                if (_booting) _lifetime.Cancel();
                await _healthTask;
            }
            if (_booting)
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.ShutdownAsync: cancelling the boot under way");
                ShowShutdownStep(Loc.Text("Stopping this computer's start-up…"));
                _lifetime.Cancel();
                if (_bootTask != null)
                {
                    await _bootTask;
                }
                System.Diagnostics.Trace.WriteLine("PersonaBotView.ShutdownAsync: boot stopped");
            }
            else
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.ShutdownAsync: saving the session");
                ShowShutdownStep(_run != null ? Loc.Text("Stopping the current task and saving your chats…") : Loc.Text("Saving your chats…"));
                await SaveSessionAsync();
                System.Diagnostics.Trace.WriteLine("PersonaBotView.ShutdownAsync: session saved");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"PersonaBotView.ShutdownAsync exit: session could not be saved, staying open: {ex}");
            HideShutdownDialog();
            _closing = false; _hoverTimer.Start();
            _status.Text = Loc.Format("Session could not be saved: {0}. PersonaBot stayed open; close again to retry.", ex.Message);
            return false;
        }
        _chatWindow?.Close();
        _rescueCancellation?.Cancel();
        if (_rescueTask != null) await _rescueTask;
        StopRecordingFor(Loc.Text("PersonaBot closed."));
        await StopClipboardAsync();
        _run?.Cancel(); _lifetime.Cancel(); _send.IsEnabled = false;
        if (_vm != null)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShutdownAsync: powering off {_machine?.Id}");
            ShowShutdownStep(Loc.Text("Powering off this computer…"));
            await _vm.DisposeAsync();
        }
        _machineLease?.Dispose(); _machineLease = null;
        ShowShutdownStep(Loc.Text("Closing…"));
        _tools?.Dispose(); _chat?.Dispose();
        _screen.Dispose();
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShutdownAsync exit: shut down, host listening={ShutdownCompleted != null}");
        ShutdownCompleted?.Invoke();
        return true;
    }

    /// <summary>
    /// Saves the chat and draft without stopping anything, for hosts that can be killed without a
    /// close (Android when the app goes to the background). A no-op while booting or closing.
    /// </summary>
    public async Task CheckpointChatAsync()
    {
        if (_preview || _booting || _closing || _chat == null || _vm == null || _vm.SupportsCheckpoints)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.CheckpointChatAsync: skipped (preview={_preview}, booting={_booting}, closing={_closing}, chat={_chat != null}, running={_vm != null}, checkpoints={_vm?.SupportsCheckpoints})");
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.CheckpointChatAsync enter: chat {_chatStore?.ActiveId}, entries={_entries.Count}, run active={_run != null}");
        try
        {
            var state = new SessionState { CpuCount = _vm.CpuCount, MemoryMb = _vm.MemoryMb, Draft = _prompt.Text ?? "", Attachment = _attachment, Interrupted = _run != null, AiPaused = _pauseReady || _pausePending, Transcript = _entries.ToList() };
            _chat.Capture(state); CaptureQueue(state);
            _chatStore?.Save(_chatStore.ActiveId, state);
            await Task.Run(() => SaveVmSession(state));
            _savedSession = state;
            System.Diagnostics.Trace.WriteLine("PersonaBotView.CheckpointChatAsync exit: saved");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"PersonaBotView.CheckpointChatAsync exit: save failed: {ex}");
            SetStatus(Loc.Format("Chat could not be saved in the background: {0}", ex.Message));
        }
    }
}
