using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.UI.Views;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions ToolActivityJsonOptions = new() { WriteIndented = true };

    private sealed class RemoteThreadTreeItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ProjectId { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public bool AutomationEnabled { get; set; }
        public string LastModifiedAt { get; set; } = string.Empty;
    }

    private sealed class RemoteProjectTreeItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int ThreadCount { get; set; }
    }

    private readonly IServiceProvider? _serviceProvider;
    private readonly LlmConfig? _llmConfig;
    private ConversationCompressionSettings? _compressionSettings;
    // Per-chat up-arrow input history, keyed by ChatSessionState.Key. Each chat gets
    // its own list so stepping back never surfaces another chat's prompts.
    private readonly Dictionary<string, InputHistoryStore> _inputHistoryBySession = new(StringComparer.Ordinal);
    private readonly int _maxHistoryEntries = 100;
    private IAIProvider? _aiProvider;
    private IToolRegistry? _toolRegistry;
    private ToolContext? _context;
    private IAutomatonControlService? _automatonControlService;
    private IDreamControlService? _dreamControlService;
    private AsyncRelayCommand? _sendMessageCommand;
    private RelayCommand? _stopGenerationCommand;
    private RelayCommand<string>? _cancelQueuedInputCommand;
    private RelayCommand<string>? _makeQueuedInputImmediateCommand;
    private CancellationTokenSource? _generationCancellation;
    private Core.Services.ConversationPersistenceService? _persistenceService;
    private Project? _activeProject;
    private ChatThread? _activeChatThread;
    private bool _suppressAutomationToggleChange;
    private bool _suppressDreamToggleChange;
    private bool _suppressUseRolesToggleChange;
    private bool _suppressTruncateToolResultsChange;
    private bool _suppressShowThinkingChange;
    private bool _suppressShowToolCallsChange;
    private bool _suppressCollapseThinkingChange;
    private bool _suppressCollapseToolCallsChange;
    private bool _suppressChatModelChange;
    private int _suppressNavigationSelection;
    private Timer? _providerReloadDebounceTimer;
    private readonly MenuItemModel _welcomeMenuItem;
    private readonly MenuItemModel _inboxMenuItem;
    private readonly MenuItemModel _groupChatMenuItem;
    private readonly MenuItemModel _directorMenuItem;
    private readonly MenuItemModel _calendarMenuItem;
    private readonly MenuItemModel _modelsMenuItem;
    private readonly MenuItemModel _musicMenuItem;
    private readonly MenuItemModel _imagesMenuItem;
    private readonly MenuItemModel _projectsMenuItem;
    private readonly MenuItemModel _devicesMenuItem;
    private readonly string? _localDeviceId;
    // Concurrent, because these five are written from the protocol thread as tree
    // responses arrive and read on the UI thread by the pruner and the browsers.
    // A plain Dictionary crashed the app outright: enumerating Keys to prune stale
    // devices while a response was writing to it throws "collection was modified",
    // and that is an unhandled exception on the dispatcher, not a dropped update.
    // Each entry is a whole value replaced per device, so per-key atomicity is all
    // this needs.
    private readonly ConcurrentDictionary<string, IReadOnlyList<RemoteThreadTreeItem>> _remoteDeviceThreads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<RemoteProjectTreeItem>> _remoteDeviceProjects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _remoteDeviceTreeFingerprints = new(StringComparer.Ordinal);
    // Tracking for request/response style polling
    private readonly ConcurrentDictionary<string, long> _remoteDeviceTreeRevisions = new(StringComparer.Ordinal);
    // Per-remote-device tree session id last observed. When a remote restarts it
    // sends a new session id; we then drop our revision tracking and request a
    // full snapshot rather than trusting a now-stale revision number.
    private readonly ConcurrentDictionary<string, string> _remoteDeviceTreeSessions = new(StringComparer.Ordinal);
    // Written from the protocol thread as conversation responses land, read from
    // the UI thread. Never enumerated, so it could not throw the way the tree
    // caches did - but concurrent writes to a plain Dictionary corrupt it, which
    // is the harder failure to recognise of the two.
    private readonly ConcurrentDictionary<string, long> _remoteConversationRevisions = new(StringComparer.Ordinal);

    // Authoritative live busy state for remote conversations, keyed on
    // "deviceId|stateId". Written only when a peer sends an explicit
    // IsProcessing.HasValue signal via conversation_updated / conversation_response.
    // Read by transcript-apply (to avoid clobbering live busy with stale persisted
    // state) and by remote menu item construction (to survive tree rebuilds).
    // All access is on the UI thread.
    private readonly Dictionary<string, RemoteConversationBusyState> _remoteConversationBusyState = new(StringComparer.Ordinal);

    private sealed record RemoteConversationBusyState(bool IsProcessing, string? StatusText, DateTimeOffset LastUpdatedAt);

    private int _remoteFullRefreshInFlight;
    private int _suppressProjectMenuSelectionRestore;
    private readonly DispatcherTimer _automationLoopTimer = new();
    private readonly DispatcherTimer _dreamLoopTimer = new();
    private int _dreamTimerTickInFlight;
    private double _lastExpandedSidebarWidth = 220;
    private readonly Dictionary<string, ChatSessionState> _chatSessions = new();
    private ChatSessionState? _currentChatSession;
    // Historical "local streaming" observer state for persisted chunk updates.
    // This is not the active send path for local-machine chats; those use the
    // protocol conversation route just like remote-device chats.
    private string? _currentLocalStreamingMessageId;
    private ChatMessage? _currentLocalStreamingMessage;
    private int _automationTimerTickInFlight;
    private MenuItemModel? _currentChatMenuItem;
    private readonly ObservableCollection<ChatMessage> _designTimeMessages = new();
    
    // Remote polling timer for request/response protocol
    private DispatcherTimer? _remotePollingTimer;
    private RemoteSessionService? _remoteSessionService;

    // UI thread synchronization for voice recognition callbacks
    private readonly SynchronizationContext? _uiSyncContext;

    // True while InputText is being set by history navigation, so the manual-edit
    // watcher does not treat the programmatic change as the user typing.
    private bool _settingInputTextFromHistory;

    // Screen viewing state
    [ObservableProperty]
    private bool _isScreenViewingActive;

    [ObservableProperty]
    private RemoteScreenViewModel? _remoteScreen;

    private IScreenViewCoordinator? _screenViewCoordinator;
    private ScreenViewDisplayService? _screenViewDisplayService;
    private string? _activeScreenViewDeviceId;

    // Queue synchronization for per-chat queued input.
    private readonly object _queueLock = new();

    // Queue UI update handler
    public event EventHandler? QueueChanged;

    // Settings persistence for UI state
    private Services.SettingsService? _settingsService;
    private DeviceTopologyService? _deviceTopologyService;
    private string? _savedSelectedMenuItemKey;
    private string? _savedSelectedViewType;
    private string? _savedSelectedProjectId;
    private string? _savedSelectedThreadId;
    private Dictionary<string, bool>? _savedExpandedMenuItems;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isProcessing;

    /// <summary>The chat on screen is compacting its context (MainWindowViewModel.CompactionStatus.cs).</summary>
    [ObservableProperty]
    private bool _isCompacting;

    [ObservableProperty]
    private string _statusText = "Connecting...";

    [ObservableProperty]
    private string _contextUsage = "Context: 0 tokens";

    [ObservableProperty]
    private string _contextUsageBadgeText = "0%";

    [ObservableProperty]
    private string _modelName = "Model: Not configured";

    partial void OnContextUsageChanged(string value)
    {
        ContextUsageBadgeText = TryExtractContextUsagePercent(value, out var percent)
            ? $"{Math.Clamp(percent, 0, 999)}%"
            : "--";
    }

    private static bool TryExtractContextUsagePercent(string? contextUsage, out int percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(contextUsage))
        {
            return false;
        }

        var percentIndex = contextUsage.LastIndexOf('%');
        if (percentIndex <= 0)
        {
            if (contextUsage.StartsWith("Context:", StringComparison.OrdinalIgnoreCase) &&
                contextUsage.Contains("tokens", StringComparison.OrdinalIgnoreCase))
            {
                percent = 0;
                return true;
            }

            return false;
        }

        var start = percentIndex - 1;
        while (start >= 0 && char.IsDigit(contextUsage[start]))
        {
            start--;
        }

        return int.TryParse(contextUsage.Substring(start + 1, percentIndex - start - 1), out percent);
    }

    [ObservableProperty]
    private string _activeProjectName = "Welcome";

    [ObservableProperty]
    private string _activeThreadName = "Start Here";

    [ObservableProperty]
    private string _activeConversationPath = string.Empty;

    public bool HasProjects => ProjectsViewModel?.Projects.Count > 0;

    public bool CanUseRolesForCurrentChat => _currentChatSession is { IsReadOnly: false };
    public bool CanShowUiControlsForCurrentChat => _currentChatSession is { IsReadOnly: false };
    public bool CanSelectChatModel => _currentChatSession != null
        && !_currentChatSession.IsReadOnly
        && !IsProcessing
        && AvailableChatModels.Count > 0;

    [ObservableProperty]
    private bool _isProjectThreadActive;

    [ObservableProperty]
    private bool _activeThreadAutomationEnabled;

    [ObservableProperty]
    private bool _activeThreadDreamEnabled;

    [ObservableProperty]
    private bool _activeChatUseRoles;

    [ObservableProperty]
    private bool _activeChatShowThinking;

    [ObservableProperty]
    private bool _activeChatShowToolCalls;

    [ObservableProperty]
    private bool _activeChatCollapseThinking;

    [ObservableProperty]
    private bool _activeChatCollapseToolCalls;

    [ObservableProperty]
    private bool _isChatControlsExpanded = true;

    [ObservableProperty]
    private ChatModelOption? _selectedChatModel;

    [ObservableProperty]
    private bool _isMultiline = false;

    [ObservableProperty]
    private bool _isAtBottom = true;

    [ObservableProperty]
    private bool _showScrollArrow = false;

    [ObservableProperty]
    private bool _showScrollUpArrow = false;

    [ObservableProperty]
    private bool _showNotification = false;

    [ObservableProperty]
    private CompactionNotificationDialogViewModel? _notificationViewModel;

    [ObservableProperty]
    private bool _showProviderShareNotification = false;

    [ObservableProperty]
    private ProviderShareNotificationDialogViewModel? _providerShareNotificationViewModel;

    private const int LargeConversationLoadMessageThreshold = 40;
    private const int DefaultMaxMessagesOnLoad = 100;
    private const int OlderMessagesBatchSize = 100;
    private const int LargeConversationLoadStateBytesThreshold = 100_000;

    // Inline dialog properties for thread operations (replaces separate dialog windows)
    [ObservableProperty]
    private bool _showThreadRenameDialog;

    [ObservableProperty]
    private bool _showThreadDeleteConfirm;

    [ObservableProperty]
    private RenameThreadDialogViewModel? _threadRenameViewModel;

    [ObservableProperty]
    private string _threadDeleteThreadName = string.Empty;

    [ObservableProperty]
    private bool _showClearChatConfirm;

    [ObservableProperty]
    private string _clearChatConfirmThreadName = string.Empty;

    [ObservableProperty]
    private string _clearChatConfirmDetail = string.Empty;

    /// <summary>
    /// Completes when the user answers the clear-chat confirmation, so the command that
    /// raised it can await the decision instead of firing and hoping.
    /// </summary>
    private TaskCompletionSource<bool>? _pendingClearChatConfirmation;

    // Tool Calls overlay (Android / single-window fallback)
    [ObservableProperty]
    private bool _showToolCallsOverlay;

    [ObservableProperty]
    private ToolCallsPopupViewModel? _toolCallsOverlayViewModel;

    [ObservableProperty]
    private bool _showToolCallDetailOverlay;

    [ObservableProperty]
    private ToolCallDetailViewModel? _toolCallDetailOverlayViewModel;

    // Net Queue overlay (Android / single-window fallback)
    [ObservableProperty]
    private bool _showNetQueueOverlay;

    [ObservableProperty]
    private NetQueueWindowViewModel? _netQueueOverlayViewModel;

    [ObservableProperty]
    private bool _showNetQueueDetailOverlay;

    [ObservableProperty]
    private NetQueueDetailViewModel? _netQueueDetailOverlayViewModel;

    // Syslog overlay (Android / single-window fallback)
    [ObservableProperty]
    private bool _showSyslogOverlay;

    [ObservableProperty]
    private string _syslogOverlayText = string.Empty;

    [ObservableProperty]
    private bool _syslogOverlayWrapEnabled;

    public string SyslogOverlayWrapLabel => $"Wrap: {(SyslogOverlayWrapEnabled ? "On" : "Off")}";

    private bool _isSyslogOverlaySubscribed;

    [ObservableProperty]
    private bool _showPermissionDialog;

    [ObservableProperty]
    private string _permissionDialogTitle = "Permission Request";

    [ObservableProperty]
    private string _permissionDialogMessage = string.Empty;

    [ObservableProperty]
    private string _permissionDialogDetails = string.Empty;

    private TaskCompletionSource<bool>? _pendingPermissionRequest;
    private bool _fullPermissionMode;

    [ObservableProperty]
    private bool _showQuestionDialog;

    [ObservableProperty]
    private string _questionDialogTitle = "Question";

    [ObservableProperty]
    private string _questionDialogMessage = string.Empty;

    [ObservableProperty]
    private bool _questionDialogMultiSelect;

    [ObservableProperty]
    private string _questionDialogFreeTextAnswer = string.Empty;

    private readonly ObservableCollection<QuestionDialogOptionViewModel> _questionDialogOptions = [];
    private TaskCompletionSource<QuestionResponse>? _pendingQuestionRequest;

    [ObservableProperty]
    private bool _showAppErrorDialog;

    [ObservableProperty]
    private string _appErrorDialogTitle = "Application Error";

    [ObservableProperty]
    private string _appErrorDialogMessage = string.Empty;

    [ObservableProperty]
    private string _appErrorDialogDetails = string.Empty;

    [ObservableProperty]
    private string _appErrorDialogCountdownText = string.Empty;

    /// <summary>
    /// "Suppress until next restart" on the application error overlay. Held in memory only, so
    /// a restart shows errors again. Errors raised while it is set still reach the syslog and
    /// the status line; only the overlay is withheld.
    /// </summary>
    [ObservableProperty]
    private bool _suppressAppErrorDialog;

    partial void OnSuppressAppErrorDialogChanged(bool value)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Application error overlay {(value ? "suppressed until the next restart" : "no longer suppressed")}");
    }

    /// <summary>
    /// How long the application error overlay stays on screen before it
    /// dismisses itself. Long enough that Operator can walk away, read it later
    /// and still copy the stack trace out of it.
    /// </summary>
    private const int AppErrorDialogCountdownSeconds = 300;

    private CancellationTokenSource? _appErrorDialogCountdownCts;

    // Sidebar navigation properties
    [ObservableProperty]
    private bool _isPaneOpen = true;

    [ObservableProperty]
    private double _sidebarWidth = 220;

    [ObservableProperty]
    private MenuItemModel? _selectedMenuItem;

    partial void OnSelectedMenuItemChanged(MenuItemModel? value)
    {
        // Tear down the embedded web chat surface before any navigation so the
        // single shared host Control is never bound into a second ChatView
        // instance (which would throw in Avalonia.Win32 and crash the app).
        ResetWebChatEmbedOnNavigation();

        if (_suppressNavigationSelection > 0)
        {
            return;
        }

        HandleSelectedMenuItemChangedAsync(value).FireAndForget();
    }

    partial void OnSidebarWidthChanged(double value)
    {
        if (value > 60)
        {
            _lastExpandedSidebarWidth = value;
            IsPaneOpen = true;
        }
        else
        {
            IsPaneOpen = false;
        }
    }

    partial void OnIsPaneOpenChanged(bool value)
    {
        if (!value && SidebarWidth > 0)
        {
            _lastExpandedSidebarWidth = SidebarWidth;
        }
    }

    // Toggle pane command for desktop/mobile hamburger menu
    public ObservableCollection<MenuItemModel> MenuItems { get; }

    // Settings ViewModel
    [ObservableProperty]
    private SettingsViewModel? _settingsViewModel;

    // Goals ViewModel (workspace-level)
    [ObservableProperty]
    private GoalsViewModel? _goalsViewModel;

    // Calendar ViewModel (project-level)
    [ObservableProperty]
    private CalendarViewModel? _calendarViewModel;

    // Inbox ViewModel (workspace-level, single global inbox of AI alerts)
    [ObservableProperty]
    private InboxViewModel? _inboxViewModel;

    // Group chat ViewModel (workspace-level, several models and agents in one channel; MULTICHAT.md)
    [ObservableProperty]
    private GroupChatViewModel? _groupChatViewModel;

    // Director ViewModel (workspace-level, the Voice Director's roster and transcript)
    [ObservableProperty]
    private DirectorViewModel? _directorViewModel;

    /// <summary>
    /// The microphone and speakers dropdowns in the chat's status bar. Same settings as the
    /// Director page's pickers; a choice applies the next time voice starts.
    /// </summary>
    public AudioDevicePickers ChatAudioDevices { get; } = new();

    // Model Studio ViewModel (workspace-level: local GGUF models and the Hugging Face
    // downloader). Created on first navigation rather than at startup, because building it
    // scans the whole model root from disk and most sessions never open it.
    [ObservableProperty]
    private ModelStudioViewModel? _modelStudioViewModel;

    // The Music page (MUSIC.md §7): the ACE-Step server, making songs by hand, and the library.
    // Built on first navigation, or at startup only when its server is set to auto start.
    [ObservableProperty]
    private MusicViewModel? _musicViewModel;

    // The Images page: generate_image offered to chats, making images by hand, and the library.
    // Built on first navigation.
    [ObservableProperty]
    private ImagesViewModel? _imagesViewModel;

    // Files ViewModel (workspace-level)
    [ObservableProperty]
    private FilesViewModel? _filesViewModel;

    // Tools ViewModel (workspace-level)
    [ObservableProperty]
    private ToolsViewModel? _toolsViewModel;

    // Projects ViewModel
    [ObservableProperty]
    private ProjectsViewModel? _projectsViewModel;

    [ObservableProperty]
    private RemoteProjectsViewModel? _remoteProjectsViewModel;

    [ObservableProperty]
    private DeviceSessionViewModel? _deviceSessionViewModel;

    [ObservableProperty]
    private RemoteConversationViewModel? _remoteConversationViewModel;

    // Voice Recognition. The composer holds a lease on the shared capture device
    // rather than its own service instance, so the Voice Director can take the
    // microphone from it cleanly instead of opening the same device a second time.
    private MicrophoneLease? _voiceRecognitionService;

    /// <summary>Saved device id, reapplied whenever the composer retakes the microphone.</summary>
    private string? _savedMicrophoneDeviceId;

    private float _currentAudioLevel;
    private System.Threading.Timer? _audioLevelTimer;
    private readonly float[] _barLevels = new float[10]; // Individual levels for each bar

    [ObservableProperty]
    private bool _isVoiceListening;

    [ObservableProperty]
    private float _voiceAudioLevel;

    // Individual bar levels for oscilloscope (for independent animation)
    [ObservableProperty]
    private float _voiceAudioLevel0;
    [ObservableProperty]
    private float _voiceAudioLevel1;
    [ObservableProperty]
    private float _voiceAudioLevel2;
    [ObservableProperty]
    private float _voiceAudioLevel3;
    [ObservableProperty]
    private float _voiceAudioLevel4;
    [ObservableProperty]
    private float _voiceAudioLevel5;
    [ObservableProperty]
    private float _voiceAudioLevel6;
    [ObservableProperty]
    private float _voiceAudioLevel7;
    [ObservableProperty]
    private float _voiceAudioLevel8;
    [ObservableProperty]
    private float _voiceAudioLevel9;

    [ObservableProperty]
    private string _voiceStatusText = "";

    // Text-to-Speech (TTS) - Three-way toggle: Off, Raw (read text), Summary (conversational brief summary)
    public enum TtsModeType { Off, Raw, Summary }

    private ITextToSpeechService? _textToSpeechService;

    /// <summary>
    /// Wraps <see cref="_textToSpeechService"/> and closes the microphone while it
    /// speaks. Null only if TTS failed to initialise.
    /// </summary>
    private HalfDuplexSpeaker? _halfDuplexSpeaker;

    private string? _pendingSummaryText;

    [ObservableProperty]
    private TtsModeType _ttsMode = TtsModeType.Off;

    // Convenience properties for UI bindings
    public bool IsTtsEnabled => TtsMode != TtsModeType.Off;
    public bool IsTtsSummaryModeEnabled => TtsMode == TtsModeType.Summary;
    public bool IsTtsRawModeEnabled => TtsMode == TtsModeType.Raw;

    [ObservableProperty]
    private bool _isTtsSpeaking;

    // Queue system observable properties
    [ObservableProperty]
    private int _queueCount;

    [ObservableProperty]
    private bool _hasQueuedItems;

    [ObservableProperty]
    private string _queueStatusText = string.Empty;

    private readonly ObservableCollection<QueuedInputItemViewModel> _queuedMessages = [];
    public ObservableCollection<QueuedInputItemViewModel> QueuedMessages => _queuedMessages;
    public ObservableCollection<RemoteProjectBrowserThreadItem> RemoteProjectThreads { get; } = [];

    [ObservableProperty]
    private string _remoteProjectBrowserTitle = "Remote Project";

    [ObservableProperty]
    private string _remoteProjectBrowserPath = string.Empty;

    [ObservableProperty]
    private string _remoteProjectBrowserDeviceName = string.Empty;

    public bool HasRemoteProjectThreads => RemoteProjectThreads.Count > 0;
    public ObservableCollection<ChatModelOption> AvailableChatModels { get; } = [];
    public ObservableCollection<QuestionDialogOptionViewModel> QuestionDialogOptions => _questionDialogOptions;
    public bool HasQuestionDialogOptions => _questionDialogOptions.Count > 0;
    public bool ShowQuestionSingleSelect => HasQuestionDialogOptions && !QuestionDialogMultiSelect;
    public bool ShowQuestionMultiSelect => HasQuestionDialogOptions && QuestionDialogMultiSelect;

    // The free-text row sits at the bottom of every question, offered or not, so the
    // user is never trapped inside the options the model happened to think of.
    public bool IsQuestionSubmitEnabled =>
        !string.IsNullOrWhiteSpace(QuestionDialogFreeTextAnswer)
        || (ShowQuestionMultiSelect && _questionDialogOptions.Any(option => option.IsSelected));


    public event EventHandler? RequestScrollToBottom;

    public event EventHandler? ProcessingCompleted;

    public void OnRequestScrollToBottom()
    {
        RequestScrollToBottom?.Invoke(this, EventArgs.Empty);
    }

    public ObservableCollection<ChatMessage> Messages => _currentChatSession?.Messages ?? _designTimeMessages;

    public bool HasOlderMessages => _currentChatSession?.HasOlderMessages ?? false;

    public string? OlderMessageDisplayText => _currentChatSession?.OlderMessageDisplayText;

    // Normal chat input can queue while its LLM is busy. A Director turn owns the
    // shared composer until its serialized private reply completes.
    // A chat that is compacting takes nothing until it has finished: what it is sent would
    // land on a context that is being rewritten underneath it.
    public bool CanSend => IsConnected &&
        _currentChatSession is { IsReadOnly: false } &&
        !IsCompacting &&
        !IsChatDirectorTypedTurnRunning;

    // Input is always enabled (even when LLM is busy)
    public bool IsInputEnabled => IsConnected && _currentChatSession is { IsReadOnly: false };

    public bool CanStopGeneration => IsConnected && _currentChatSession is { IsReadOnly: false };

    public double CurrentSessionScrollOffsetY => _currentChatSession?.ScrollOffsetY ?? 0;

    public ICommand SendMessageCommand => _sendMessageCommand ??= new AsyncRelayCommand(SendMessageAsync, () => CanSend);

    public ICommand StopGenerationCommand => _stopGenerationCommand!;

    public ICommand ToggleVoiceRecognitionCommand { get; }

    public ICommand StopTtsCommand { get; }

    /// <summary>Turns the Voice Director on and off. See MainWindowViewModel.Director.cs.</summary>
    public ICommand ToggleDirectorCommand { get; }

    public ICommand StopScreenViewCommand { get; }

    public ICommand ClearInputCommand { get; }

    public ICommand ClearConversationCommand { get; }
    public ICommand CompactConversationCommand { get; }
    public ICommand TogglePermissionModeCommand { get; }
    public ICommand ToggleChatControlsPanelCommand { get; }
    public ICommand ReloadCurrentChatCommand { get; }
    public ICommand ReloadTreeCommand { get; }
    public ICommand CreateRemoteProjectThreadCommand { get; }
    public ICommand OpenRemoteProjectThreadCommand { get; }

    // Queue commands
    public ICommand CancelQueuedInputCommand => _cancelQueuedInputCommand ??= new RelayCommand<string>(CancelQueuedInput);

    public ICommand MakeQueuedInputImmediateCommand => _makeQueuedInputImmediateCommand ??= new RelayCommand<string>(MakeQueuedInputImmediate);

    // Thread context menu commands
    public ICommand RenameThreadCommand { get; }

    public ICommand CloneThreadCommand { get; }

    public ICommand DeleteThreadCommand { get; }

    public ICommand LoadOlderMessagesCommand { get; }

    public IReadOnlyList<RemoteSessionQueueSnapshotItem> GetNetworkQueueSnapshot()
    {
        if (_serviceProvider == null)
        {
            return [];
        }

        return _serviceProvider.GetRequiredService<RemoteSessionService>().GetInboundStateUpdateSnapshot();
    }


    private void OnProviderChanged(object? sender, EventArgs e)
    {
        AutomatonDebug.Log("[MainWindowViewModel] OnProviderChanged called – scheduling debounced reload");
        // Coalesce rapid successive saves (e.g. reorder + edit) into a single reload.
        // Each new event resets the 150 ms timer; only the last one fires.
        _providerReloadDebounceTimer?.Dispose();
        _providerReloadDebounceTimer = new Timer(_ =>
        {
            AutomatonDebug.Log("[MainWindowViewModel] Debounce timer fired – executing ReloadProviderAsync");
            ReloadProviderAsync().FireAndForget();
        }, null, dueTime: 150, period: Timeout.Infinite);
    }

    private void OnSystemPromptChanged(object? sender, EventArgs e)
    {
        ApplySystemPromptChangeAsync().FireAndForget();
    }

    private void OnMicrophoneChanged(object? sender, string? deviceId)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnMicrophoneChanged called! Device: {deviceId}");
        if (_voiceRecognitionService != null && deviceId != null)
        {
            _voiceRecognitionService.SelectedDeviceId = deviceId;
            AutomatonDebug.Log($"[MainWindowViewModel] Microphone device set to: {deviceId}");
        }
    }



    private static ConversationCompressionSettings BuildCompressionSettings(LlmConfig? llmConfig, ProviderConfig? providerConfig = null)
    {
        var effectiveContextLimit = providerConfig?.MaxContextTokens
            ?? llmConfig?.ContextLimitTokens
            ?? 90000;

        return new ConversationCompressionSettings
        {
            ContextLimitTokens = effectiveContextLimit,
            RecentMessagesToKeep = llmConfig?.RecentMessagesToKeep ?? 12,
            SummaryMaxCharacters = llmConfig?.SummaryMaxCharacters ?? 6000
        };
    }

    private sealed record ResolvedChatModelSelection(string ProviderKey, string ModelId, ProviderConfig ProviderConfig, bool UsesDefault);

    private static List<ChatModelOption> BuildChatModelOptions(AppConfig config)
    {
        // Shared with the hosts that actually run the turns, so the picker cannot
        // offer a pair the turn runner would resolve differently.
        return ConversationModelResolver.BuildModelOptions(config)
            .Select(option => new ChatModelOption(
                option.ProviderKey,
                option.ModelId,
                option.Label,
                option.IsDefault))
            .ToList();
    }




    private string _workingDirectory = Environment.CurrentDirectory;

    public MainWindowViewModel() : this(null, null, null)
    {
        // Design-time constructor
        IsConnected = true;
        StatusText = "Ready";
        ModelName = "Model: Claude (Design)";
        ActiveConversationPath = _workingDirectory;
        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
    }

    public MainWindowViewModel(IServiceProvider? serviceProvider, LlmConfig? llmConfig = null, string? workingDirectory = null)
    {
        // Capture UI thread context for dispatching voice recognition callbacks
        _uiSyncContext = SynchronizationContext.Current;
        AutomatonDebug.Log($"[MainWindowViewModel] Constructor: UI SyncContext = {_uiSyncContext?.GetType().Name ?? "null"}");

        _welcomeMenuItem = new MenuItemModel("Welcome", UiIcons.AppLogo, "Welcome");
        _inboxMenuItem = new MenuItemModel("Inbox", UiIcons.Inbox, "Inbox");
        _groupChatMenuItem = new MenuItemModel("Group chat", UiIcons.Chat, "GroupChat");
        _directorMenuItem = new MenuItemModel("Director", UiIcons.Microphone, "Director");
        _calendarMenuItem = new MenuItemModel("Calendar", UiIcons.Calendar, "Calendar");
        _modelsMenuItem = new MenuItemModel("Models", UiIcons.Models, "Models");
        _musicMenuItem = new MenuItemModel("Music", UiIcons.Music, "Music");
        _imagesMenuItem = new MenuItemModel("Images", UiIcons.Image, "Images");
        _projectsMenuItem = new MenuItemModel("Projects", UiIcons.Projects, "Projects")
        {
            IsExpanded = true
        };
        _devicesMenuItem = new MenuItemModel("Devices", UiIcons.Device, "Devices")
        {
            IsExpanded = true
        };
        MenuItems =
        [
            _welcomeMenuItem,
            _directorMenuItem,
            _inboxMenuItem,
            _groupChatMenuItem,
            _calendarMenuItem,
            _modelsMenuItem,
            _musicMenuItem,
            _imagesMenuItem,
            _projectsMenuItem,
            _devicesMenuItem,
            new MenuItemModel("Settings", UiIcons.Settings, "Settings")
        ];

        _serviceProvider = serviceProvider;
        _llmConfig = llmConfig;
        _workingDirectory = workingDirectory ?? Environment.CurrentDirectory;
        InitializeChatDirector();
        ActiveConversationPath = _workingDirectory;
        ProjectsViewModel = new ProjectsViewModel(
            _workingDirectory,
            serviceProvider?.GetService<IExternalStorageAccessService>());
        ProjectsViewModel.ThreadSelected += OnProjectThreadSelected;
        // Only a head that can spawn processes registers a supervisor, so this is how the
        // headless affordance stays absent on Android rather than failing when pressed.
        ProjectsViewModel.CanAddHeadlessThread =
            serviceProvider?.GetService<Core.Interfaces.IHeadlessHostSupervisor>() != null;
        HookProjectsViewModel(ProjectsViewModel);
        ProjectsViewModel.InitializeAsync().FireAndForget();
        // The headless callback is supplied only when this head can spawn hosts at all; the
        // remote device is then asked whether it can, since nothing advertises that.
        RemoteProjectsViewModel = new RemoteProjectsViewModel(
            CreateRemoteProjectThreadFromProjectAsync,
            OpenRemoteProjectThreadFromProjectAsync,
            serviceProvider?.GetService<Core.Interfaces.IHeadlessHostSupervisor>() != null
                ? CreateRemoteHeadlessProjectThreadFromProjectAsync
                : null);
        RemoteProjectsViewModel.ThreadSelected += OnRemoteProjectThreadSelected;

        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
        _compressionSettings = BuildCompressionSettings(_llmConfig);
        _sendMessageCommand = new AsyncRelayCommand(SendMessageAsync, () => CanSend);
        InitializeAttachments();
        _stopGenerationCommand = new RelayCommand(StopGeneration, () => CanStopGeneration);
        _cancelQueuedInputCommand = new RelayCommand<string>(CancelQueuedInput);
        _makeQueuedInputImmediateCommand = new RelayCommand<string>(MakeQueuedInputImmediate);
        ToggleVoiceRecognitionCommand = new RelayCommand(ToggleVoiceRecognition);
        StopTtsCommand = new RelayCommand(StopTts);
        ToggleDirectorCommand = new RelayCommand(ToggleDirector);
        StopScreenViewCommand = new AsyncRelayCommand(StopScreenViewAsync);
        ClearInputCommand = new RelayCommand(ClearInput);
        ClearConversationCommand = new RelayCommand(ClearConversation);
        CompactConversationCommand = new AsyncRelayCommand(CompactConversationAsync);
        TogglePermissionModeCommand = new RelayCommand(TogglePermissionMode);
        ToggleChatControlsPanelCommand = new RelayCommand(ToggleChatControlsPanel);
        ReloadCurrentChatCommand = new AsyncRelayCommand(ReloadCurrentChatAsync);
        ReloadTreeCommand = new AsyncRelayCommand(ReloadTreeAsync);
        CreateRemoteProjectThreadCommand = new AsyncRelayCommand(CreateRemoteProjectThreadAsync);
        OpenRemoteProjectThreadCommand = new AsyncRelayCommand<RemoteProjectBrowserThreadItem>(OpenRemoteProjectThreadAsync);
        RenameThreadCommand = new AsyncRelayCommand<RenameThreadDialogViewModel>(async vm => await RenameThreadAsync(vm));
        CloneThreadCommand = new AsyncRelayCommand<MenuItemModel>(CloneThreadAsync);
        DeleteThreadCommand = new AsyncRelayCommand<MenuItemModel>(DeleteThreadAsync);
        LoadOlderMessagesCommand = new AsyncRelayCommand(LoadOlderMessagesAsync);
        // Manual edits to the composer leave input-history navigation (see
        // OnViewModelPropertyChanged in MainWindowViewModel.History.cs).
        PropertyChanged += OnViewModelPropertyChanged;
        Automaton.UI.Services.AppErrorReporter.ErrorReported += OnAppErrorReported;
        SystemEvents.OnInboxItemAdded += OnInboxItemAdded;
        IsChatControlsExpanded = false;

        if (serviceProvider != null)
        {
            InitializeServicesAsync().FireAndForget();
            _settingsService = serviceProvider.GetRequiredService<Services.SettingsService>();
            _deviceTopologyService = serviceProvider.GetRequiredService<DeviceTopologyService>();
            var remoteSessionService = serviceProvider.GetRequiredService<RemoteSessionService>();
            _localDeviceId = serviceProvider.GetRequiredService<DeviceIdentityService>().LoadOrCreate().DeviceId;
            _deviceTopologyService.TopologyChanged += OnTopologyChanged;

            // Ready to receive before anything is ever sent from here: a machine that has
            // not itself sent a project must still accept one.
            AttachFileTransfer();
            remoteSessionService.ProviderShareReceived += OnProviderShareReceived;

            // Request/Response event handlers for new protocol
            remoteSessionService.TreeSnapshotReceived += OnTreeSnapshotReceived;
            remoteSessionService.TreeResponseReceived += OnTreeResponseReceived;
            remoteSessionService.ConversationResponseReceived += OnConversationResponseReceived;
            remoteSessionService.ConversationUpdatedReceived += OnConversationUpdatedReceived;
            remoteSessionService.ConversationStopRequested += OnRemoteConversationStopRequested;
            remoteSessionService.RemotePermissionRequestReceived += (_, args) =>
                _ = HandleRemotePermissionRequestAsync(args.SourceDeviceId, args.Body);
            remoteSessionService.RemoteQuestionRequestReceived += (_, args) =>
                _ = HandleRemoteQuestionRequestAsync(args.SourceDeviceId, args.Body);
            serviceProvider.GetRequiredService<ConnectionRuntimeStatusService>().StatusChanged += OnConnectionRuntimeStatusChanged;
            SystemEvents.OnApplicationResumed += OnApplicationResumed;
            
            // Store reference for polling
            _remoteSessionService = remoteSessionService;

            // Initialize remote polling timer for request/response style protocol
            _remotePollingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _remotePollingTimer.Tick += OnRemotePollingTimerTick;
            _remotePollingTimer.Start();

            // Wire up interactive callbacks on RemoteConversationService so that
            // permission requests and questions from tools show dialogs in the UI.
            var remoteConvService = serviceProvider.GetService<IRemoteConversationService>() as RemoteConversationService;
            if (remoteConvService != null)
            {
                remoteConvService.AskPermissionCallback = RequestPermissionAsync;
                remoteConvService.AskQuestionCallback = RequestQuestionAsync;
                // To the chat the tool ran for. This used to be the chat on screen, so one
                // chat's background jobs and errors appeared in whichever chat was open.
                remoteConvService.UIMessageCallback = (stateId, message) =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var session = FindSessionForStateId(stateId);
                        if (session == null)
                        {
                            AutomatonDebug.Log($"[MainWindowViewModel] Tool notice for {stateId} not shown: that chat is not open here ({message.Content})");
                            return;
                        }

                        _ = HandleUIMessage(session, message);
                    });
                AutomatonDebug.Log("[MainWindowViewModel] Wired interactive callbacks to RemoteConversationService");
            }

            SystemEvents.OnConversationSavedDetailed += OnConversationStateSavedDetailed;
            CalendarService.Changed += OnChatCalendarChanged;
            SystemEvents.OnConversationStreamingUpdated += OnConversationStreamingUpdated;
            SystemEvents.OnConversationContextUsage += OnConversationContextUsage;
            SystemEvents.OnConversationStreamEvent += OnConversationStreamEvent;
            SystemEvents.OnConversationGenerationStatusChanged += OnConversationGenerationStatusChanged;
            SystemEvents.OnRemoteThreadRenamed += OnRemoteThreadRenamed;
            SystemEvents.OnRemoteThreadRemoved += OnRemoteThreadRemoved;
            SystemEvents.OnThreadArchiveChanged += OnThreadArchiveChanged;
            RebuildDevicesMenu();
            InitializeAutomationLoopTimer();
            InitializeDreamLoopTimer();
            InitializeUiStateAsync().FireAndForget();

            ChatAudioDevices.StatusChanged += text => StatusText = text;
            ChatAudioDevices.Initialise(_serviceProvider.GetService<Automaton.Core.Services.IConfigService>());
            InitializeComputerPane();

            // Initialize screen viewing services
            _screenViewCoordinator = serviceProvider.GetService<IScreenViewCoordinator>();
            if (_screenViewCoordinator != null)
            {
                _screenViewCoordinator.ScreenFrameReceived += OnScreenFrameReceived;
            }
            _screenViewDisplayService = serviceProvider.GetService<ScreenViewDisplayService>();
            if (_screenViewDisplayService != null)
            {
                _screenViewDisplayService.BitmapReady += OnScreenBitmapReady;
            }
        }
    }




    private async void OnAutomationLoopTimerTick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _automationTimerTickInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            if (!ShouldKeepAutomationLoopTimerRunning())
            {
                UpdateAutomationLoopTimerState();
                return;
            }

            var session = _currentChatSession;
            if (session == null || _automatonControlService == null)
            {
                return;
            }

            var delay = _automatonControlService.GetDelayUntilNextIteration(session.Context, DateTimeOffset.UtcNow);
            if (delay == null || delay > TimeSpan.Zero)
            {
                return;
            }

            await TryInjectAutomatonPromptAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _automationTimerTickInFlight, 0);
        }
    }


    private bool ShouldKeepAutomationLoopTimerRunning()
    {
        // Loops are per chat: what matters is whether this chat's loop is running.
        var loopContext = _currentChatSession?.Context;
        if (loopContext == null || _automatonControlService?.IsRunningFor(loopContext) != true)
        {
            return false;
        }

        return IsProjectThreadActive
            && ActiveThreadAutomationEnabled
            && _activeChatThread != null
            && _currentChatSession != null;
    }

    private bool ShouldKeepDreamLoopTimerRunning()
    {
        if (_dreamControlService?.GetStatus().IsRunning != true)
        {
            return false;
        }

        return IsProjectThreadActive
            && ActiveThreadDreamEnabled
            && _activeChatThread != null
            && _currentChatSession != null;
    }

    private async void OnDreamLoopTimerTick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _dreamTimerTickInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            if (!ShouldKeepDreamLoopTimerRunning())
            {
                UpdateDreamLoopTimerState();
                return;
            }

            var session = _currentChatSession;
            if (session == null || _dreamControlService == null)
            {
                return;
            }

            var delay = _dreamControlService.GetDelayUntilNextIteration(session.Context.Directory, DateTimeOffset.UtcNow);
            if (delay == null || delay > TimeSpan.Zero)
            {
                return;
            }

            await TryInjectDreamPromptAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _dreamTimerTickInFlight, 0);
        }
    }

    private void InitializeTextToSpeechService(Services.AppSettings settings)
    {
        try
        {
            // Set TTS provider if saved
            if (settings.TextToSpeechProvider.HasValue)
            {
                TextToSpeechServiceFactory.SetProvider(settings.TextToSpeechProvider.Value);
                AutomatonDebug.Log($"[MainWindowViewModel] Using saved TTS provider: {settings.TextToSpeechProvider}");
            }

            // Create the selected service before replacing the current one. The
            // HalfDuplexSpeaker is stable because the Director voice loop keeps it;
            // switching the service behind that speaker makes a saved Settings
            // change apply to subsequent direct voice responses immediately.
            var previousService = _textToSpeechService;
            var selectedService = TextToSpeechServiceFactory.Create(
                TextToSpeechServiceFactory.CurrentProvider,
                settings.KittenTtsVoice);
            selectedService.SpeechCompleted += OnTtsSpeechCompleted;
            selectedService.ErrorOccurred += OnTtsErrorOccurred;
            _textToSpeechService = selectedService;

            // Everything the app says goes out through here, which closes the
            // microphone for the duration so the app cannot transcribe itself.
            if (_halfDuplexSpeaker == null)
            {
                _halfDuplexSpeaker = new HalfDuplexSpeaker(selectedService, MicrophoneArbiter.Instance);
            }
            else
            {
                _halfDuplexSpeaker.ReplaceTextToSpeechService(selectedService);
            }

            if (previousService != null)
            {
                previousService.SpeechCompleted -= OnTtsSpeechCompleted;
                previousService.ErrorOccurred -= OnTtsErrorOccurred;
                previousService.Stop();
                (previousService as IDisposable)?.Dispose();
            }

            // Speech output no longer has an independent user mode. The chat Director
            // microphone enables Summary for its lifetime; otherwise output is off.
            // Ignore legacy persisted Raw/Summary values so an upgrade cannot leave
            // hidden speech enabled without its owning microphone control.
            TtsMode = TtsModeType.Off;
            AutomatonDebug.Log("[TTS] Initialized off; chat Director owns summary output");
            OnPropertyChanged(nameof(IsTtsEnabled));
            OnPropertyChanged(nameof(IsTtsSummaryModeEnabled));
            OnPropertyChanged(nameof(IsTtsRawModeEnabled));

            if (_textToSpeechService != null)
            {
                _textToSpeechService.Volume = settings.TtsVolume > 0 ? settings.TtsVolume : 1.0f;
                _textToSpeechService.Rate = settings.TtsRate > 0 ? settings.TtsRate : 1.0f;
                AutomatonDebug.Log($"[MainWindowViewModel] TTS initialized - Mode: {TtsMode}");

                // Test TTS at startup to verify it works
                AutomatonDebug.Log("[MainWindowViewModel] Testing TTS with a short phrase...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1000); // Wait for app to fully load
                    try
                    {
                        //await _textToSpeechService.SpeakAsync("Text to speech is ready.");
                        AutomatonDebug.Log("[MainWindowViewModel] TTS test completed");
                    }
                    catch (Exception ex)
                    {
                        AutomatonDebug.LogError($"[MainWindowViewModel] TTS test failed: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to initialize TTS: {ex.Message}");
            _textToSpeechService = null;
            _halfDuplexSpeaker = null;
        }
    }

    private void OnTtsSpeechCompleted(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            IsTtsSpeaking = false;
        });
    }

    private void OnTtsErrorOccurred(object? sender, string error)
    {
        AutomatonDebug.Log($"[TTS] Error: {error}");
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            IsTtsSpeaking = false;
        });
    }


    private void OnGoalsChanged(object? sender, GoalChangedEventArgs e)
    {
        if (_serviceProvider == null)
        {
            return;
        }

        var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();

        switch (e.ChangeType)
        {
            case GoalChangeType.Add:
                if (e.Goal != null)
                {
                    remoteSessionService.SendGoalAdd(
                        e.ProjectId,
                        e.Goal.Id,
                        e.Goal.Description,
                        e.Goal.WorkingFolder,
                        e.Goal.SuccessCriteria,
                        e.Goal.Milestones?.Select(m => new GoalMilestoneBody
                        {
                            Id = m.Id,
                            Description = m.Description,
                            Criteria = m.Criteria,
                            DependsOn = m.DependsOn
                        }).ToList(),
                        e.Goal.Plan,
                        e.Goal.DownloadedDocs?.Select(d => new GoalDownloadedDocBody
                        {
                            Id = d.Id,
                            Title = d.Title,
                            SourceUrl = d.SourceUrl,
                            RelativePath = d.RelativePath,
                            ContentType = d.ContentType,
                            Summary = d.Summary,
                            FetchedAt = d.FetchedAt?.ToString("O") ?? string.Empty
                        }).ToList());
                }
                else
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] OnGoalsChanged: Add failed - goal is null for project {e.ProjectId}");
                }
                break;

            case GoalChangeType.Update:
            case GoalChangeType.Move:
                if (e.Goal != null)
                {
                    remoteSessionService.SendGoalUpdate(
                        e.ProjectId,
                        e.Goal.Id,
                        e.Goal.Description,
                        e.Goal.WorkingFolder,
                        e.Goal.SuccessCriteria,
                        e.Goal.Milestones?.Select(m => new GoalMilestoneBody
                        {
                            Id = m.Id,
                            Description = m.Description,
                            Criteria = m.Criteria,
                            DependsOn = m.DependsOn
                        }).ToList(),
                        e.Goal.Plan,
                        e.Goal.DownloadedDocs?.Select(d => new GoalDownloadedDocBody
                        {
                            Id = d.Id,
                            Title = d.Title,
                            SourceUrl = d.SourceUrl,
                            RelativePath = d.RelativePath,
                            ContentType = d.ContentType,
                            Summary = d.Summary,
                            FetchedAt = d.FetchedAt?.ToString("O") ?? string.Empty
                        }).ToList(),
                        status: e.Goal.Status.ToString());
                }
                else
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] OnGoalsChanged: Update/Move failed - goal is null for project {e.ProjectId}");
                }
                break;

            case GoalChangeType.Delete:
                if (e.Goal != null)
                {
                    remoteSessionService.SendGoalDelete(e.ProjectId, e.Goal.Id);
                }
                else
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] OnGoalsChanged: Delete failed - goal is null for project {e.ProjectId}");
                }
                break;
        }
    }

    private void OnTopologyChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PruneDisconnectedRemoteCaches();
            RebuildDevicesMenu();
        });
        _ = RefreshRemoteStateAfterResumeAsync("topology change");
    }


    /// <summary>
    /// Runs the configured roles for an in-process turn — that is, the Auto/Dream loop,
    /// which still generates locally. Normal chats are executed by the conversation host
    /// and get their roles pass from RemoteConversationService instead; both call into
    /// <see cref="RoleExecutionService"/> so the behaviour stays identical.
    /// </summary>
    private async Task<int> RunConfiguredRolesAsync(ChatSessionState session, string latestUserMessage, bool isAutomationTurn)
    {
        AutomatonDebug.Log($"[Roles] Enter {nameof(RunConfiguredRolesAsync)} - sessionNull={session == null}, isAutomationTurn={isAutomationTurn}");

        if (session == null)
        {
            AutomatonDebug.LogWarning($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - session was null");
            return 0;
        }

        if (!session.UseRolesEnabled)
        {
            AutomatonDebug.Log($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - roles are disabled for this chat");
            return 0;
        }

        if (_aiProvider == null || _llmConfig == null || session.Context == null)
        {
            AutomatonDebug.LogWarning($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - hasProvider={_aiProvider != null}, hasLlmConfig={_llmConfig != null}, hasContext={session.Context != null}");
            return 0;
        }

        var config = LoadCurrentAppConfig();
        var providerFactory = _serviceProvider?.GetService<Automaton.AI.Interfaces.IProviderFactory>();
        var resolveRoleModel = config != null && providerFactory != null
            ? RoleExecutionService.CreateRoleModelResolver(config, providerFactory, _llmConfig.MaxTokens)
            : null;
        var roleResponses = await RoleExecutionService.RunRolesAsync(
            config,
            _aiProvider,
            _llmConfig.Model,
            _llmConfig.MaxTokens,
            session.Context.Messages,
            session.Context.Directory,
            session.Context.ProjectPath,
            latestUserMessage,
            isAutomationTurn,
            onRoleFailed: (roleKey, error) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.Messages.Add(ChatMessage.SystemMessage($"Role '{roleKey}' failed: {error}"));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            }),
            session.Context.CancellationToken,
            resolveRoleModel: resolveRoleModel,
            workContext: RoleExecutionService.LoadWorkContext(session.Context.ProjectId, session.Context.SessionId)).ConfigureAwait(false);

        foreach (var roleResponse in roleResponses)
        {
            session.Context.Messages.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "assistant",
                Content = RoleExecutionService.FormatRoleContent(roleResponse.RoleName, roleResponse.Text)
            });

            var displayedResponse = roleResponse;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.Messages.Add(ChatMessage.RoleAssistantMessage(displayedResponse.RoleName, displayedResponse.Text));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            });
        }

        AutomatonDebug.Log($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - responses={roleResponses.Count}");
        return roleResponses.Count;
    }

    private async Task<QuestionResponse> RequestQuestionAsync(QuestionRequest request)
    {
        var completion = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingQuestionRequest = completion;
            QuestionDialogTitle = "Question";
            QuestionDialogMessage = request.Question;
            QuestionDialogMultiSelect = request.MultiSelect;
            QuestionDialogFreeTextAnswer = string.Empty;

            foreach (var option in _questionDialogOptions)
            {
                option.PropertyChanged -= OnQuestionDialogOptionPropertyChanged;
            }

            _questionDialogOptions.Clear();
            foreach (var option in request.Options)
            {
                var viewModel = new QuestionDialogOptionViewModel
                {
                    Label = option.Label,
                    Description = option.Description,
                    Markdown = option.Markdown,
                    IsSelected = false
                };
                viewModel.PropertyChanged += OnQuestionDialogOptionPropertyChanged;
                _questionDialogOptions.Add(viewModel);
            }

            RaiseQuestionDialogStateChanged();
            ShowQuestionDialog = true;
        });

        // Bounded, because this dialog blocks the turn. The person it opened in
        // front of may be somewhere else entirely, and a chat parked forever on an
        // unanswered question is indistinguishable from a crash on every other
        // device watching it.
        var completed = await Task.WhenAny(
            completion.Task,
            Task.Delay(QuestionRequest.AnswerTimeout)).ConfigureAwait(false);

        if (!ReferenceEquals(completed, completion.Task))
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] {nameof(RequestQuestionAsync)} - no answer within {QuestionRequest.AnswerTimeout.TotalMinutes:F0} minutes, closing the question");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Only if this is still the question on screen: another may have
                // replaced it while this one was waiting.
                if (ReferenceEquals(_pendingQuestionRequest, completion))
                {
                    ResolvePendingQuestion(QuestionResponse.Unanswered());
                }
                else
                {
                    completion.TrySetResult(QuestionResponse.Unanswered());
                }
            });
        }

        var response = await completion.Task.ConfigureAwait(false);
        AutomatonDebug.Log($"[MainWindowViewModel] {nameof(RequestQuestionAsync)} - answered, timedOut={response.TimedOut}, answerLength={response.Answer?.Length ?? 0}");
        return response;
    }


    private static string BuildPermissionDetails(PermissionRequest request)
    {
        var lines = new List<string>();

        foreach (var kvp in request.Metadata)
        {
            var value = kvp.Value switch
            {
                null => string.Empty,
                JsonElement element => element.ToString(),
                JsonNode node => node.ToJsonString(),
                _ => kvp.Value.ToString() ?? string.Empty
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                lines.Add($"{kvp.Key}: {value}");
            }
        }

        if (request.Patterns.Count > 0)
        {
            lines.Add($"patterns: {string.Join(", ", request.Patterns)}");
        }

        if (request.Always.Count > 0)
        {
            lines.Add($"always: {string.Join(", ", request.Always)}");
        }

        return string.Join(Environment.NewLine, lines);
    }




    public void SelectPendingQuestionOption(QuestionDialogOptionViewModel? option)
    {
        if (option == null || QuestionDialogMultiSelect)
        {
            return;
        }

        ResolvePendingQuestion(new QuestionResponse
        {
            Answer = option.Label,
            SelectedOptions = new List<string> { option.Label }
        });
    }

    public void SubmitPendingQuestion()
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(SubmitPendingQuestion)} - multiSelect={ShowQuestionMultiSelect}, options={_questionDialogOptions.Count}, typedLength={QuestionDialogFreeTextAnswer?.Length ?? 0}");

        // Anything the user typed beats the offered options: they only reached for the
        // keyboard because none of the buttons said what they meant.
        if (!string.IsNullOrWhiteSpace(QuestionDialogFreeTextAnswer))
        {
            var typed = QuestionDialogFreeTextAnswer.Trim();
            AutomatonDebug.Log($"[MainWindowViewModel] {nameof(SubmitPendingQuestion)} - answering with typed response, length={typed.Length}");
            ResolvePendingQuestion(new QuestionResponse
            {
                Answer = typed,
                SelectedOptions = new List<string>()
            });

            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(SubmitPendingQuestion)} - resolved with typed response");
            return;
        }

        if (ShowQuestionMultiSelect)
        {
            var selections = _questionDialogOptions
                .Where(option => option.IsSelected)
                .Select(option => option.Label)
                .ToList();

            if (selections.Count == 0)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(SubmitPendingQuestion)} - nothing selected and nothing typed, ignoring");
                return;
            }

            AutomatonDebug.Log($"[MainWindowViewModel] {nameof(SubmitPendingQuestion)} - answering with {selections.Count} selected option(s)");
            ResolvePendingQuestion(new QuestionResponse
            {
                Answer = string.Join(", ", selections),
                SelectedOptions = selections
            });

            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(SubmitPendingQuestion)} - resolved with selected options");
            return;
        }

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(SubmitPendingQuestion)} - no answer to submit");
    }


    partial void OnQuestionDialogFreeTextAnswerChanged(string value)
    {
        OnPropertyChanged(nameof(IsQuestionSubmitEnabled));
    }




    private void PersistFullPermissionMode()
    {
        if (_settingsService == null)
        {
            return;
        }

        try
        {
            var settings = _settingsService.LoadSettings();
            settings.FullPermissionMode = _fullPermissionMode;
            _settingsService.SaveSettings(settings);
            AutomatonDebug.Log($"[MainWindowViewModel] Persisted permission mode: {(_fullPermissionMode ? "FULL" : "ASK")}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to persist permission mode: {ex.Message}");
        }
    }

    public bool IsFullPermissionMode => _fullPermissionMode;

    /// <summary>
    /// The Perm button's label. When the global override in Settings is set it wins, and the
    /// label says so, or the button would claim ASK while everything was being allowed.
    /// </summary>
    public string PermissionModeLabel => CurrentPermissionOverride() switch
    {
        PermissionOverride.All => "Perm: ALL (Settings)",
        PermissionOverride.Ask => "Perm: ASK (Settings)",
        _ => _fullPermissionMode ? "Perm: FULL" : "Perm: ASK"
    };

    /// <summary>The global permission override, read live from the shared config.</summary>
    private string CurrentPermissionOverride()
    {
        try
        {
            var configService = _serviceProvider?.GetService<Core.Services.IConfigService>();
            return PermissionOverride.Normalize(configService?.LoadOrCreateConfig().PermissionOverride);
        }
        catch (Exception ex)
        {
            // Unreadable config: fall back to the chat's own setting rather than fail the request.
            AutomatonDebug.LogWarning($"[MainWindowViewModel] Could not read the permission override, using the chat's own setting: {ex.Message}");
            return PermissionOverride.None;
        }
    }
    public string ChatControlsToggleLabel => IsChatControlsExpanded ? "Hide" : "Show";

    private void OnAppErrorReported(object? sender, Automaton.UI.Services.AppErrorReport report)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(OnAppErrorReported)} - report={(report == null ? "<null>" : report.Title)}");

        if (report == null)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Exit {nameof(OnAppErrorReported)} - null report, nothing to show");
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (SuppressAppErrorDialog)
            {
                AutomatonDebug.LogWarning($"[MainWindowViewModel] {nameof(OnAppErrorReported)}: overlay suppressed until the next restart - '{report.Title}': {report.Summary}");
                StatusText = report.Title;
                return;
            }

            AppErrorDialogTitle = report.Title;
            AppErrorDialogMessage = report.Summary;
            AppErrorDialogDetails = report.Details;
            ShowAppErrorDialog = true;
            StatusText = report.Title;
            StartAppErrorDialogCountdown();
        });

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(OnAppErrorReported)} - overlay queued for '{report.Title}'");
    }

    /// <summary>
    /// Restarts the auto-dismiss countdown for the application error overlay.
    /// A fresh error replaces whatever was on screen, so it also replaces the
    /// timer rather than inheriting the remainder of the previous one.
    /// </summary>
    private void StartAppErrorDialogCountdown()
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(StartAppErrorDialogCountdown)} - seconds={AppErrorDialogCountdownSeconds}");

        CancelAppErrorDialogCountdown();

        var cts = new CancellationTokenSource();
        _appErrorDialogCountdownCts = cts;
        var token = cts.Token;
        var remaining = AppErrorDialogCountdownSeconds;
        AppErrorDialogCountdownText = FormatAppErrorCountdown(remaining);

        _ = Task.Run(async () =>
        {
            try
            {
                while (remaining > 0 && !token.IsCancellationRequested)
                {
                    await Task.Delay(1000, token);
                    remaining--;

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        AppErrorDialogCountdownText = FormatAppErrorCountdown(remaining);

                        if (remaining <= 0)
                        {
                            AutomatonDebug.Log("[MainWindowViewModel] App error overlay countdown expired - auto dismissing");
                            DismissAppErrorDialog();
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                AutomatonDebug.Log("[MainWindowViewModel] App error overlay countdown cancelled");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] App error overlay countdown failed: {ex.Message}");
            }
        }, token);

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(StartAppErrorDialogCountdown)} - timer running");
    }

    private void CancelAppErrorDialogCountdown()
    {
        var cts = _appErrorDialogCountdownCts;
        if (cts == null)
        {
            return;
        }

        _appErrorDialogCountdownCts = null;
        cts.Cancel();
        cts.Dispose();
        AutomatonDebug.Log($"[MainWindowViewModel] {nameof(CancelAppErrorDialogCountdown)} - previous countdown stopped");
    }

    private static string FormatAppErrorCountdown(int secondsRemaining)
    {
        if (secondsRemaining <= 0)
        {
            return "Closing...";
        }

        var span = TimeSpan.FromSeconds(secondsRemaining);
        return $"Closing in {span.Minutes}:{span.Seconds:D2}";
    }

    public void DismissAppErrorDialog()
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(DismissAppErrorDialog)} - wasVisible={ShowAppErrorDialog}");

        CancelAppErrorDialogCountdown();
        ShowAppErrorDialog = false;
        AppErrorDialogTitle = "Application Error";
        AppErrorDialogMessage = string.Empty;
        AppErrorDialogDetails = string.Empty;
        AppErrorDialogCountdownText = string.Empty;

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(DismissAppErrorDialog)} - overlay hidden");
    }

    private void TogglePermissionMode()
    {
        _fullPermissionMode = !_fullPermissionMode;
        PersistFullPermissionMode();
        OnPropertyChanged(nameof(IsFullPermissionMode));
        OnPropertyChanged(nameof(PermissionModeLabel));
        AddSystemMessage(_fullPermissionMode
            ? "Permission mode set to FULL. Tool calls will auto-approve."
            : "Permission mode set to ASK. Tool calls will prompt for approval.");

        var permissionOverride = CurrentPermissionOverride();
        if (permissionOverride != PermissionOverride.None)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Perm toggled while the global override is '{permissionOverride}'");
            AddSystemMessage($"The global permission override in Settings is '{permissionOverride}', so it decides until it is set back to 'none'.");
        }

        // Propagate to the server-side conversation service
        try
        {
            var session = _currentChatSession;
            if (session != null && _serviceProvider != null)
            {
                var stateId = GetConversationStateId(session);
                if (!string.IsNullOrWhiteSpace(stateId))
                {
                    var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                    remoteSessionService.SendConversationSetPermissionMode(stateId, _fullPermissionMode);
                    AutomatonDebug.Log($"[MainWindowViewModel] Sent permission mode to server: {(_fullPermissionMode ? "FULL" : "ASK")} for state {stateId}");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to send permission mode to server: {ex.Message}");
        }
    }

    private void ToggleChatControlsPanel()
    {
        IsChatControlsExpanded = !IsChatControlsExpanded;
    }

    partial void OnIsChatControlsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ChatControlsToggleLabel));
    }



    private ChatSessionState GetOrCreateSession(string sessionKey, string workingDirectory, string persistencePath, Project? project = null, string? threadId = null)
    {
        if (_chatSessions.TryGetValue(sessionKey, out var existingSession))
        {
            return existingSession;
        }

        var session = new ChatSessionState
        {
            Key = sessionKey,
            WorkingDirectory = workingDirectory,
            PersistencePath = persistencePath,
            Messages = [],
            Context = null!,
            PersistenceService = null!,
            StatusText = "Ready",
            ContextUsage = "Context: 0 tokens",
            ThreadId = threadId
        };

        session.Context = CreateConversationContext(workingDirectory, session, project);
        session.PersistenceService = CreatePersistenceService(persistencePath, workingDirectory);
        session.Messages.CollectionChanged += (_, e) => OnSessionMessagesCollectionChanged(session, e);

        _chatSessions[sessionKey] = session;
        return session;
    }



    public void UpdateCurrentSessionScrollState(double offsetY, bool isAtBottom, bool isAtTop, bool showScrollArrow, bool showScrollUpArrow)
    {
        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.ScrollOffsetY = offsetY;
        _currentChatSession.IsAtBottom = isAtBottom;
        _currentChatSession.ShowScrollArrow = showScrollArrow;
        _currentChatSession.ShowScrollUpArrow = showScrollUpArrow;

        IsAtBottom = isAtBottom;
        ShowScrollArrow = showScrollArrow;
        ShowScrollUpArrow = showScrollUpArrow;
    }

    /// <summary>
    /// Sets the current chat menu item and updates its IsProcessing to match the current session.
    /// </summary>




    private void OnVoiceTextRecognized(object? sender, string text)
    {
        AutomatonDebug.Log($"[Voice] OnVoiceTextRecognized called with: '{text}'");

        // Dispatch to UI thread using Avalonia Dispatcher
        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[Voice] Dispatcher posting recognized text: '{text}'");
            AppendRecognizedText(text);
        });
    }

    private void AppendRecognizedText(string text)
    {
        AutomatonDebug.Log($"[Voice] Recognized text: '{text}'");

        // Append recognized text to input
        if (!string.IsNullOrEmpty(InputText) && !InputText.EndsWith(" ") && !InputText.EndsWith("\n"))
        {
            InputText += " ";
        }
        InputText += text;
    }

    private void OnVoiceListeningStateChanged(object? sender, EventArgs e)
    {
        IsVoiceListening = _voiceRecognitionService?.IsListening ?? false;
        if (!IsVoiceListening)
        {
            VoiceAudioLevel = 0f;
            _currentAudioLevel = 0f;
            StopAudioLevelTimer();
        }
        else
        {
            StartAudioLevelTimer();
        }
    }

    private void OnVoiceAudioLevelChanged(object? sender, float level)
    {
        // Store the current audio level
        _currentAudioLevel = level;
    }

    private void OnVoiceStatusChanged(object? sender, string status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            VoiceStatusText = status;
        });
    }

    /// <summary>
    /// Auto-submits dictated input once the speaker has paused. Raised by the
    /// recognition service only after every captured utterance has been
    /// transcribed and appended, so InputText is complete by the time this runs.
    /// </summary>
    private void OnSpeechEndedAfterSilence(object? sender, EventArgs e)
    {
        AutomatonDebug.Log("[Voice] OnSpeechEndedAfterSilence - entry");

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVoiceListening)
            {
                AutomatonDebug.Log("[Voice] Auto-submit skipped - no longer in voice mode");
                return;
            }

            if (string.IsNullOrWhiteSpace(InputText))
            {
                AutomatonDebug.Log("[Voice] Auto-submit skipped - input is empty");
                return;
            }

            if (!CanSend)
            {
                AutomatonDebug.Log("[Voice] Auto-submit skipped - CanSend is false");
                return;
            }

            AutomatonDebug.Log($"[Voice] Auto-submitting {InputText.Length} chars after speech pause");
            SendMessageCommand.Execute(null);
        });

        AutomatonDebug.Log("[Voice] OnSpeechEndedAfterSilence - exit");
    }

    private void StartAudioLevelTimer()
    {
        StopAudioLevelTimer();
        _audioLevelTimer = new System.Threading.Timer(AudioLevelTimerCallback, null, 0, 33); // ~30 FPS
    }

    private void StopAudioLevelTimer()
    {
        _audioLevelTimer?.Dispose();
        _audioLevelTimer = null;
    }

    private void AudioLevelTimerCallback(object? state)
    {
        var targetLevel = _currentAudioLevel;

        // Dispatch to UI thread
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Update individual bar levels with wave effect
            double time = DateTime.Now.TimeOfDay.TotalSeconds;
            double baseWave = Math.Sin(time * 8) * 0.3; // Base wave factor

            for (int i = 0; i < 10; i++)
            {
                double wavePhase = Math.Sin(time * 8 + i * 0.5) * 0.2; // Phase offset per bar
                double waveFactor = 0.6 + baseWave + wavePhase;
                waveFactor = Math.Clamp(waveFactor, 0.3, 1.0);

                float newLevel = targetLevel * (float)waveFactor;

                // Apply decay to individual bar
                float currentBarLevel = _barLevels[i];
                if (newLevel > currentBarLevel)
                {
                    _barLevels[i] = newLevel; // Rise quickly
                }
                else if (currentBarLevel > 0.01f)
                {
                    _barLevels[i] = currentBarLevel * 0.85f; // Decay slower
                }
                else
                {
                    _barLevels[i] = 0f;
                }
            }

            // Update the observable properties
            VoiceAudioLevel0 = _barLevels[0];
            VoiceAudioLevel1 = _barLevels[1];
            VoiceAudioLevel2 = _barLevels[2];
            VoiceAudioLevel3 = _barLevels[3];
            VoiceAudioLevel4 = _barLevels[4];
            VoiceAudioLevel5 = _barLevels[5];
            VoiceAudioLevel6 = _barLevels[6];
            VoiceAudioLevel7 = _barLevels[7];
            VoiceAudioLevel8 = _barLevels[8];
            VoiceAudioLevel9 = _barLevels[9];

            // Also update the main level for backward compatibility
            VoiceAudioLevel = targetLevel;
        });
    }


    private async Task<Dictionary<string, JsonSchema>> GetToolSchemasAsync(IToolRegistry toolRegistry)
    {
        var schemas = new Dictionary<string, JsonSchema>();
        var toolIds = await toolRegistry.GetToolIdsAsync();
        var shouldExposeSecondOpinion = HasMultipleEnabledProviders();
        var shouldExposeMusic = IsMusicEnabled();
        var shouldExposeImages = IsImagesOffered();
        var shouldExposeFaces = IsFaceDetectOffered();
        var shouldExposeCamera = IsCameraLookOffered();
        var shouldExposeVps = IsVpsOffered();

        foreach (var toolId in toolIds)
        {
            if (VpsToolInfo.IsGatedTool(toolId) && !shouldExposeVps)
            {
                continue;
            }

            if (Core.Faces.FaceDetectToolInfo.IsGatedTool(toolId) && !shouldExposeFaces)
            {
                continue;
            }

            if (Core.Faces.FaceDetectToolInfo.IsCameraTool(toolId) && !shouldExposeCamera)
            {
                continue;
            }

            if (toolId == "get_second_opinion" && !shouldExposeSecondOpinion)
            {
                continue;
            }

            if (Core.Music.MusicToolOutput.IsGatedTool(toolId) && !shouldExposeMusic)
            {
                continue;
            }

            if (Core.Images.ImageToolOutput.IsGatedTool(toolId) && !shouldExposeImages)
            {
                continue;
            }

            var tool = await toolRegistry.GetToolAsync(toolId);
            if (tool != null)
            {
                schemas[tool.Id] = tool.Parameters;
            }
        }

        return schemas;
    }

    /// <summary>camera_look is offered only once "Offer camera snapshots to chats" is ticked on the Faces tab.</summary>
    /// <summary>The vps tool is offered unless switched off in the VPS settings.</summary>
    private bool IsVpsOffered()
    {
        try
        {
            var config = _serviceProvider?.GetService<IConfigService>()?.LoadOrCreateConfig();
            return VpsToolInfo.IsOffered(config?.Vps);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.IsVpsOffered: {ex.Message}");
            return true;
        }
    }

    private bool IsCameraLookOffered()
    {
        try
        {
            var config = _serviceProvider?.GetService<IConfigService>()?.LoadOrCreateConfig();
            return Core.Faces.FaceDetectToolInfo.IsCameraOffered(config?.FaceDetect);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.IsCameraLookOffered: {ex.Message}");
            return false;
        }
    }

    /// <summary>face_detect is offered only once "Offer to chats" is ticked on the Models page, Faces tab.</summary>
    private bool IsFaceDetectOffered()
    {
        try
        {
            var config = _serviceProvider?.GetService<IConfigService>()?.LoadOrCreateConfig();
            return Core.Faces.FaceDetectToolInfo.IsOffered(config?.FaceDetect);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.IsFaceDetectOffered: {ex.Message}");
            return false;
        }
    }

    /// <summary>generate_image is offered only once turned on on the Images page, with sd-cli there.</summary>
    private bool IsImagesOffered()
    {
        try
        {
            var config = _serviceProvider?.GetService<IConfigService>()?.LoadOrCreateConfig();
            return Core.Images.ImageGenerationService.IsOffered(config?.Images);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.IsImagesOffered: {ex.Message}");
            return false;
        }
    }

    /// <summary>generate_music is offered only once Music is turned on (MUSIC.md §4).</summary>
    private bool IsMusicEnabled()
    {
        if (_serviceProvider == null)
        {
            return false;
        }

        try
        {
            var configService = _serviceProvider.GetRequiredService<Core.Services.IConfigService>();
            return configService.LoadOrCreateConfig().Music?.Enabled == true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.IsMusicEnabled: could not read the config ({ex.Message}); not offering generate_music");
            return false;
        }
    }

    private bool HasMultipleEnabledProviders()
    {
        if (_serviceProvider == null)
        {
            return false;
        }

        try
        {
            var configService = _serviceProvider.GetRequiredService<Core.Services.IConfigService>();
            var config = configService.LoadOrCreateConfig();
            return config.Providers.Values.Count(provider => provider.Enabled) > 1;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateContextUsage()
    {
        if (_currentChatSession != null)
        {
            UpdateSessionContextUsage(_currentChatSession);
        }
    }



    private async Task<string?> GenerateCompactionSummaryAsync(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens,
        CancellationToken cancellationToken)
    {
        if (_aiProvider == null || messages.Count == 0)
        {
            return null;
        }

        var transcript = BuildCompactionTranscript(messages, settings);
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return null;
        }

        var compactionPrompt = new List<Message>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content = "You are compacting older conversation history for continued agentic work. Summarize the provided transcript into a dense working-memory note. Preserve user goals, constraints, decisions, file paths, code changes, bugs, TODOs, open questions, tool results, and any unresolved threads. Prefer precise facts over prose. Use short sections with compact bullets. Do not invent details."
            },
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content =
                    $"The conversation reached about {estimatedTokens} estimated tokens and should be compacted below the safe threshold of {triggerTokens}.\n\n" +
                    $"Produce a compact summary that will help continue the work accurately. Keep it under {settings.GetAdaptiveSummaryCharacterLimit()} characters.\n\n" +
                    $"Transcript to compact:\n{transcript}"
            }
        };

        var response = await _aiProvider.GenerateResponseAsync(
            compactionPrompt,
            new Dictionary<string, JsonSchema>(),
            model: _llmConfig?.Model ?? "claude-sonnet-4-20250514",
            temperature: 0.2,
            // No reply limit sized to the summary: a model that reasons first spent one on
            // reasoning and returned nothing. The prompt names the size.
            maxTokens: _llmConfig?.MaxTokens,
            cancellationToken: cancellationToken);

        return response.Text;
    }

    partial void OnInputTextChanged(string value)
    {
        OnInputTextChangedForReplySuggestion(value);
        OnPropertyChanged(nameof(CanSend));
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    partial void OnIsProcessingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(CanStopGeneration));
        OnPropertyChanged(nameof(CanSelectChatModel));
        _sendMessageCommand?.NotifyCanExecuteChanged();
        _stopGenerationCommand?.NotifyCanExecuteChanged();
    }

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(IsInputEnabled));
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    partial void OnIsMultilineChanged(bool value)
    {
        if (_serviceProvider != null)
        {
            var settingsService = _serviceProvider.GetRequiredService<Services.SettingsService>();
            var settings = settingsService.LoadSettings();
            settings.IsMultiline = value;
            settingsService.SaveSettings(settings);
        }
    }

    partial void OnActiveThreadAutomationEnabledChanged(bool value)
    {
        // A loop is about to drive the chat, so nobody is waiting to type the suggestion.
        if (value)
        {
            CancelReplySuggestion(_currentChatSession, "Auto switched on");
        }

        if (_suppressAutomationToggleChange)
        {
            return;
        }

        if (_activeChatThread == null)
        {
            return;
        }

        // Auto and Dream are mutually exclusive — only one prompt-injection loop can drive a chat.
        if (value && ActiveThreadDreamEnabled)
        {
            SetActiveThreadDreamToggle(false);
            ToggleThreadDreamAsync(false).FireAndForget();
        }

        _activeChatThread.IsAutomationEnabled = value;
        ToggleThreadAutomationAsync(value).FireAndForget();
    }

    partial void OnActiveThreadDreamEnabledChanged(bool value)
    {
        // A loop is about to drive the chat, so nobody is waiting to type the suggestion.
        if (value)
        {
            CancelReplySuggestion(_currentChatSession, "Dream switched on");
        }

        if (_suppressDreamToggleChange)
        {
            return;
        }

        if (_activeChatThread == null)
        {
            return;
        }

        // Auto and Dream are mutually exclusive.
        if (value && ActiveThreadAutomationEnabled)
        {
            SetActiveThreadAutomationToggle(false);
            ToggleThreadAutomationAsync(false).FireAndForget();
        }

        _activeChatThread.IsDreamEnabled = value;
        ToggleThreadDreamAsync(value).FireAndForget();
    }

    partial void OnActiveChatUseRolesChanged(bool value)
    {
        if (_suppressUseRolesToggleChange)
        {
            return;
        }

        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.UseRolesEnabled = value;
        SaveConversationStateAsync(_currentChatSession, updateMetadata: false).FireAndForget();
    }

    partial void OnActiveChatShowThinkingChanged(bool value)
    {
        if (_suppressShowThinkingChange)
        {
            return;
        }

        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.ShowThinkingEnabled = value;
        ReprocessChatHistory();
        SaveConversationStateAsync(_currentChatSession, updateMetadata: false).FireAndForget();
    }

    partial void OnActiveChatShowToolCallsChanged(bool value)
    {
        if (_suppressShowToolCallsChange)
        {
            return;
        }

        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.ShowToolCallsEnabled = value;
        ReprocessChatHistory();
        SaveConversationStateAsync(_currentChatSession, updateMetadata: false).FireAndForget();
    }

    partial void OnActiveChatCollapseThinkingChanged(bool value)
    {
        if (_suppressCollapseThinkingChange)
        {
            return;
        }

        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.CollapseThinkingEnabled = value;
        ReprocessChatHistory();
        SaveConversationStateAsync(_currentChatSession, updateMetadata: false).FireAndForget();
    }

    partial void OnActiveChatCollapseToolCallsChanged(bool value)
    {
        if (_suppressCollapseToolCallsChange)
        {
            return;
        }

        if (_currentChatSession == null)
        {
            return;
        }

        _currentChatSession.CollapseToolCallsEnabled = value;
        ReprocessChatHistory();
        SaveConversationStateAsync(_currentChatSession, updateMetadata: false).FireAndForget();
    }

    /// <summary>
    /// Reprocesses the chat history to update tool entry visibility based on show settings.
    /// </summary>

    /// <summary>
    /// Updates visibility settings on all message parts in a message.
    /// </summary>



    /// <summary>
    /// Sets the ActiveChatShowThinking property without triggering the change handler.
    /// </summary>

    /// <summary>
    /// Sets the ActiveChatShowToolCalls property without triggering the change handler.
    /// </summary>

    partial void OnSelectedChatModelChanged(ChatModelOption? value)
    {
        if (_suppressChatModelChange || _currentChatSession == null || value == null)
        {
            return;
        }

        if (value.IsDefault)
        {
            _currentChatSession.SelectedProviderKey = null;
            _currentChatSession.SelectedModelId = null;
        }
        else
        {
            _currentChatSession.SelectedProviderKey = value.ProviderKey;
            _currentChatSession.SelectedModelId = value.ModelId;
        }

        UpdateDisplayedModelName(_currentChatSession);
        ApplySelectedChatModelOverrideAsync(_currentChatSession).FireAndForget();
    }

    /// <summary>
    /// Toggles the automaton (autonomous) mode
    /// </summary>

    // The two below were a dialog over the whole window; the names are kept for the callers
    // that compact from this window rather than through the host. They now mark the chat as
    // compacting and report into it (MainWindowViewModel.CompactionStatus.cs).
    private void BeginCompactionNotificationDialog()
    {
        var session = _currentChatSession;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _locallyCompactingSession = session;
            SetSessionCompacting(session, true);
        });
    }

    private void ShowCompactionNotificationDialog(int estimatedTokens, int finalTokens, int triggerTokens, int limitTokens)
    {
        var current = _currentChatSession;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var session = _locallyCompactingSession ?? current;
            _locallyCompactingSession = null;
            ReportCompaction(session, new RemoteConversationStreamEvent
            {
                Kind = "compaction_completed",
                EstimatedTokens = estimatedTokens,
                FinalTokens = finalTokens,
                TriggerTokens = triggerTokens,
                LimitTokens = limitTokens
            });
        });
    }

    /// Shows the shared notification overlay with "Synchronizing chat" text.
    /// The overlay's dim background masks the message list so the user does
    /// not see the heavy reformat / scroll-jump that ObservableCollection.Reset
    /// triggers when ApplyRemoteTranscriptToSession has to fall back to
    /// ReplaceAll. Caller is responsible for invoking CloseCompactionNotification
    /// when the apply is done.
    public void BeginSyncNotificationDialog()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            NotificationViewModel?.Dispose();
            NotificationViewModel = new CompactionNotificationDialogViewModel
            {
                Title = "Synchronizing chat",
                Message = "Reconciling conversation with server...",
                OnClose = CloseCompactionNotification
            };
            ShowNotification = true;
        });
    }

    private sealed record ConversationLoadEstimate(bool IsLarge, int? MessageCount);

    private void OnProviderShareNotification(object? sender, string message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ProviderShareNotificationViewModel?.Dispose();
            ProviderShareNotificationViewModel = new ProviderShareNotificationDialogViewModel
            {
                OnClose = CloseProviderShareNotification
            };
            ProviderShareNotificationViewModel.Show("Provider Share", message, countdownSeconds: 0);
            ShowProviderShareNotification = true;
        });
    }

    private void OnInboxItemAdded(InboxItem item)
    {
        var title = string.IsNullOrWhiteSpace(item.Title) ? "Inbox Alert" : item.Title.Trim();
        var message = string.IsNullOrWhiteSpace(item.Message) ? "New inbox alert received." : item.Message.Trim();

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ProviderShareNotificationViewModel?.Dispose();
            ProviderShareNotificationViewModel = new ProviderShareNotificationDialogViewModel
            {
                OnClose = CloseProviderShareNotification
            };

            ProviderShareNotificationViewModel.Show(title, message, countdownSeconds: 0, subtitle: "Inbox Alert");
            ShowProviderShareNotification = true;
        });
    }

    private void OnProviderShareReceived(object? sender, ProviderShareReceivedEventArgs e)
    {
        var message = $"Provider broadcast received from {e.SourceDeviceName}: {e.ProviderKey} - {e.Message}";
        OnProviderShareNotification(sender, message);
    }

    public void CloseProviderShareNotification()
    {
        ProviderShareNotificationViewModel?.Dispose();
        ShowProviderShareNotification = false;
        ProviderShareNotificationViewModel = null;
    }

    // Tool Calls overlay methods

    /// <summary>
    /// Result of slash command processing
    /// </summary>
    private enum SlashCommandResult
    {
        NotHandled,  // Input doesn't start with /
        Handled,     // Command was processed
        Exit         // Application should exit
    }

    /// <summary>
    /// Handles slash commands before sending messages to the LLM
    /// </summary>
    private async Task<SlashCommandResult> TryHandleSlashCommandAsync(string inputText)
    {
        if (!inputText.StartsWith("/"))
        {
            return SlashCommandResult.NotHandled;
        }

        var command = inputText.Trim().ToLowerInvariant();

        return command switch
        {
            "/compact" => await HandleCompactCommandAsync(),
            "/clear" => HandleClearCommand(),
            "/clearcode" => HandleClearCodeCommand(),
            "/showcontext" => HandleShowContextCommand(),
            "/quit" => HandleQuitCommand(),
            _ => HandleUnknownCommand(command)
        };
    }

    /// <summary>
    /// Forces conversation compaction
    /// </summary>
    private async Task<SlashCommandResult> HandleCompactCommandAsync()
    {
        await CompactConversationAsync(addSlashCommandMessage: true);
        return SlashCommandResult.Handled;
    }

    private async Task CompactConversationAsync(bool addSlashCommandMessage)
    {
        var context = _currentChatSession?.Context ?? _context;
        if (context == null || _compressionSettings == null)
        {
            AddSystemMessage("Compaction not available");
            return;
        }

        InputText = string.Empty;
        if (addSlashCommandMessage)
        {
            AddUserMessage("/compact");
        }

        try
        {
            BeginCompactionNotificationDialog();
            var compaction = await CompactContextToFitIfNeededAsync(context, force: true);

            if (compaction.Applied)
            {
                UpdateContextUsage();
                if (_currentChatSession != null && ReferenceEquals(context, _currentChatSession.Context))
                {
                    await SaveConversationStateAsync(_currentChatSession, updateMetadata: false);
                }

                ShowCompactionNotificationDialog(compaction.StartingTokens, compaction.FinalTokens, compaction.TriggerTokens, compaction.LimitTokens);
            }
            else
            {
                CloseCompactionNotification();
                AddSystemMessage("Context compaction was not applied (context may already be compact)");
            }
        }
        catch (Exception ex)
        {
            CloseCompactionNotification();
            AddErrorMessage($"Compaction failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Clears the conversation
    /// </summary>

    /// <summary>
    /// Clears code preview (no-op for Desktop client currently)
    /// </summary>

    /// <summary>
    /// Shows context snapshot
    /// </summary>

    /// <summary>
    /// Exits the application
    /// </summary>

    /// <summary>
    /// Handles unknown slash commands
    /// </summary>
    private SlashCommandResult HandleUnknownCommand(string command)
    {
        InputText = string.Empty;
        AddUserMessage(command);
        AddErrorMessage($"Unknown command: {command}. Available commands: /compact, /clear, /clearcode, /showcontext, /quit");
        return SlashCommandResult.Handled;
    }

    /// <summary>
    /// Adds a user message to the UI
    /// </summary>

    /// <summary>
    /// Adds a system message to the UI
    /// </summary>

    /// <summary>
    /// Adds an error message to the UI
    /// </summary>

    /// <summary>
    /// Loads saved conversation state from disk asynchronously
    /// </summary>
    private async Task<bool> LoadSavedConversationStateAsync(ChatSessionState session)
    {
        if (session.PersistenceService == null || session.Context == null)
        {
            AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Skipping load: PersistenceService={session.PersistenceService != null}, Context={session.Context != null}");
            return false;
        }

        // Don't reload if already loaded in this session
        if (session.IsLoaded)
        {
            AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Skipping load: session already loaded (Messages.Count={session.Messages.Count})");
            return true;
        }

        var loadingNotificationShown = false;

        try
        {
            AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Loading saved state for key={session.Key}, persistencePath={session.PersistencePath}");
            var savedState = await session.PersistenceService.LoadStateAsync();

            if (savedState != null && savedState.Messages.Count > 0)
            {
                AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Found saved state with {savedState.Messages.Count} messages, SessionId={savedState.SessionId}");

                // Restore the context from saved state
                session.Context.SessionId = savedState.SessionId;
                session.Context.MessageId = savedState.MessageId;
                session.UseRolesEnabled = savedState.UseRolesEnabled;
                session.ShowThinkingEnabled = savedState.ShowThinkingEnabled;
                session.ShowToolCallsEnabled = savedState.ShowToolCallsEnabled;
                session.SelectedProviderKey = string.IsNullOrWhiteSpace(savedState.SelectedProviderKey) ? null : savedState.SelectedProviderKey;
                session.SelectedModelId = string.IsNullOrWhiteSpace(savedState.SelectedModelId) ? null : savedState.SelectedModelId;
                session.ReasoningEffort = ReasoningEffortSettings.Normalize(savedState.ReasoningEffort);
                session.Verbosity = ResponseVerbosity.Normalize(savedState.Verbosity);
                session.ContextResyncPending = false;
                if (ReferenceEquals(session, _currentChatSession))
                {
                    SetActiveChatUseRoles(session.UseRolesEnabled);
                    SetActiveChatShowThinking(session.ShowThinkingEnabled);
                    SetActiveChatShowToolCalls(session.ShowToolCallsEnabled);
                    SetActiveChatCollapseThinking(session.CollapseThinkingEnabled);
                    SetActiveChatCollapseToolCalls(session.CollapseToolCallsEnabled);
                    SyncActiveChatReasoningEffort(session);
                    SyncActiveChatVerbosity(session);
                    SyncActiveTaskList(session);
                    SyncChatWorkers(session);
                    RefreshChatModelOptions(session);
                }

                var showLoadingDialog = savedState.Messages.Count >= LargeConversationLoadMessageThreshold;
                if (showLoadingDialog)
                {
                    await BeginConversationLoadingNotificationAsync(ActiveThreadName,
                        messageCount: savedState.Messages.Count,
                        totalMessageCount: savedState.Messages.Count);
                    loadingNotificationShown = true;
                    await Task.Delay(75);
                }

                var restoredMessages = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    () => BuildRestoredMessagesFromSavedState(savedState));

                // Clear current messages only after the restore payload has been built successfully.
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Restoring {savedState.Messages.Count} messages to UI...");
                    session.Messages.ReplaceAll(restoredMessages);
                    AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Messages restored. UI Messages.Count={session.Messages.Count}");
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    {
                        OnRequestScrollToBottom();
                    }
                });

                if (showLoadingDialog)
                {
                    CloseCompactionNotification();
                }

                // Add saved messages to context (excluding system message which is already there)
                var existingSystemMessage = session.Context.Messages.FirstOrDefault(m => m.Role == "system");
                session.Context.Messages = new List<Message> { existingSystemMessage! };

                foreach (var message in savedState.Messages)
                {
                    if (message.Role != "system")
                    {
                        session.Context.Messages.Add(message);
                    }
                }
                RefreshSystemPromptIfSafe(session);

                var shouldCompact = ShouldRunCompaction(session.Context);
                if (shouldCompact && ReferenceEquals(session, _currentChatSession))
                {
                    BeginCompactionNotificationDialog();
                }

                var compaction = await CompactContextToFitIfNeededAsync(session.Context);
                if (compaction.Applied)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        ShowCompactionNotificationDialog(compaction.StartingTokens, compaction.FinalTokens, compaction.TriggerTokens, compaction.LimitTokens);
                    });
                }
                else if (shouldCompact && ReferenceEquals(session, _currentChatSession))
                {
                    CloseCompactionNotification();
                }

                session.IsLoaded = true;
                UpdateSessionContextUsage(session);
                AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Successfully restored {savedState.Messages.Count} messages for session {session.Key}");
                return true;
            }
            else
            {
                AutomatonDebug.Log($"[LoadSavedConversationStateAsync] No saved state found or empty messages for key={session.Key}");
            }
        }
        catch (Exception ex)
        {
            if (loadingNotificationShown)
            {
                CloseCompactionNotification();
            }

            AutomatonDebug.LogError($"[LoadSavedConversationStateAsync] Error loading saved conversation: {ex.Message}");
            AutomatonDebug.Log($"[LoadSavedConversationStateAsync] Stack trace: {ex.StackTrace}");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.Messages.Add(ChatMessage.SystemMessage($"Failed to load saved conversation: {ex.Message}"));
            });
        }

        UpdateSessionContextUsage(session);
        return false;
    }

    /// <summary>
    /// Restores messages from saved conversation state to the UI
    /// </summary>
    /// <summary>
    /// Wraps a restored message's attachments for display, dropping any whose
    /// bytes could not be read back.
    /// </summary>
    private static List<ChatAttachmentViewModel>? RestoreAttachmentViews(
        List<Core.Models.ChatAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return null;
        }

        var views = attachments
            .Where(a => !string.IsNullOrEmpty(a.Base64Data) || !string.IsNullOrEmpty(a.TextContent))
            .Select(a => new ChatAttachmentViewModel(a))
            .ToList();

        return views.Count == 0 ? null : views;
    }

    private List<ChatMessage> BuildRestoredMessagesFromSavedState(
        Core.Models.ConversationState savedState,
        bool includeRestorationNotice = true)
    {
        // Filter out system message and restore user/assistant/tool messages
        var restoredMessages = new List<ChatMessage>();
        var restoredCount = 0;
        var savedMessages = savedState.Messages ?? [];
        ChatMessage? currentAssistantMessage = null;

        foreach (var message in savedMessages)
        {
            if (message.Role == "system") continue; // Skip system message

            if (message.Role == "user")
            {
                // Add user message to UI, carrying any files it was sent with.
                // Without this the images vanish the moment a conversation is
                // restored or reconciled, which is every save.
                var userMsg = ChatMessage.UserMessage(
                    message.Content ?? string.Empty,
                    RestoreAttachmentViews(message.Attachments));
                restoredMessages.Add(userMsg);
                restoredCount++;
                currentAssistantMessage = null;
            }
            else if (message.Role == "assistant")
            {
                var createdAssistantMessage = false;
                if (currentAssistantMessage == null)
                {
                    currentAssistantMessage = ChatMessage.AssistantMessage(string.Empty);
                    restoredMessages.Add(currentAssistantMessage);
                    createdAssistantMessage = true;
                }

                AppendRestoredAssistantMessage(currentAssistantMessage, message);

                foreach (var part in message.Parts ?? [])
                {
                    if (part.Type == "tool" && !string.IsNullOrEmpty(part.Tool))
                    {
                        var toolArgs = part.State?.Input;
                        currentAssistantMessage.AddToolEntry(CreateToolCallActivityEntry(part.Tool, toolArgs));
                    }
                }

                if (createdAssistantMessage)
                {
                    if (string.IsNullOrWhiteSpace(currentAssistantMessage.Content))
                    {
                        restoredMessages.Remove(currentAssistantMessage);
                        currentAssistantMessage = null;
                    }
                    else
                    {
                        restoredCount++;
                    }
                }
            }
            else if (message.Role == "tool")
            {
                var toolName = message.Parts?.FirstOrDefault()?.Tool ?? "unknown";
                if (currentAssistantMessage == null)
                {
                    currentAssistantMessage = ChatMessage.AssistantMessage(string.Empty);
                    restoredMessages.Add(currentAssistantMessage);
                }

                currentAssistantMessage.AddToolEntry(CreateToolResultActivityEntry(toolName, new ToolResult
                {
                    Title = toolName,
                    Output = message.Content ?? string.Empty
                }));
            }
        }

        NumberVisibleMessages(restoredMessages, startIndex: 1);

        if (includeRestorationNotice)
        {
            var lastSaved = savedState.LastSavedAt.DateTime;
            var sessionPreview = savedState.SessionId.Length > 8
                ? savedState.SessionId[..8]
                : savedState.SessionId;
            restoredMessages.Add(ChatMessage.SystemMessage($"{UiText.RestoredConversationPrefix}{lastSaved:MMMM dd, yyyy HH:mm}"));
            restoredMessages.Add(ChatMessage.SystemMessage($"   Session: {sessionPreview}... | Messages restored: {restoredCount}"));
        }

        return restoredMessages;
    }

    /// <summary>
    /// Appends message content, reasoning (think blocks), and tool parts to an assistant message.
    /// Used by both transcript loading and streaming updates to ensure consistent rendering.
    /// </summary>
    private static void AppendAssistantMessageContent(ChatMessage assistantMessage, Message message)
    {
        // Check if content already has complete  blocks - if so, don't process reasoning parts
        // as they would be duplicative and cause corruption
        var contentHasThinkBlocks = message.Content?.Contains("<think>", StringComparison.Ordinal) == true;

        // Handle reasoning parts → think blocks (only if content doesn't already have them)
        if (!contentHasThinkBlocks)
        {
            foreach (var reasoningPart in (message.Parts ?? []).Where(part => part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text)))
            {
                assistantMessage.AppendThinkBlock(reasoningPart.Text!);
            }
        }

        // Handle content
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            assistantMessage.AppendContent(message.Content);
        }

        // Handle tool parts
        foreach (var part in message.Parts ?? [])
        {
            if (part.Type == "tool" && !string.IsNullOrEmpty(part.Tool))
            {
                assistantMessage.AddToolEntry(CreateToolCallActivityEntry(part.Tool, part.State?.Input));
            }
        }
    }

    [Obsolete("Use AppendAssistantMessageContent instead for unified message handling")]
    private static void AppendRestoredAssistantMessage(ChatMessage assistantMessage, Message message)
    {
        AppendAssistantMessageContent(assistantMessage, message);
    }

    /// <summary>
    /// Saves the current conversation state to disk
    /// </summary>

    /// <summary>
    /// Handler for conversation state saved event
    /// </summary>

    /// <summary>
    /// Saves conversation state after a message is processed
    /// Called at the end of SendMessageAsync
    /// </summary>

}

/// <summary>
/// ViewModel for the rename thread dialog
/// </summary>
public partial class RenameThreadDialogViewModel : ObservableObject
{
    public MenuItemModel? MenuItem { get; init; }

    [ObservableProperty]
    private string _threadName = string.Empty;

    [ObservableProperty]
    private bool _isConfirmed;

    public Action? OnConfirm { get; set; }
    public Action? OnCancel { get; set; }

    public void Confirm()
    {
        IsConfirmed = true;
        OnConfirm?.Invoke();
    }

    public void Cancel()
    {
        OnCancel?.Invoke();
    }
}



