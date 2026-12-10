using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.WebUi;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.AI.Director;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyslogSeverity = Automaton.Core.Services.Syslog.Severity;

namespace Automaton.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IConfigService _configService;
    private readonly SettingsService _settingsService;
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly IConnectionRuntimeCoordinator? _connectionRuntimeCoordinator;
    private readonly IMasterCertificateService? _masterCertificateService;
    private readonly RemoteSessionService? _remoteSessionService;
    private bool _suppressRoleChangeTracking;
    private AppConfig _config = new();
    private AppSettings _appSettings = new();
    private DeviceIdentity _deviceIdentity = new();
    private ConnectionConfig _connectionConfig = new();
    private List<Style>? _activeFontStyles;
    private bool _suppressSettingsChangeTracking;
    
    // Event to notify when provider config changes
    public event EventHandler? ProviderChanged;
    // Event to notify when microphone settings change
    public event EventHandler<string?>? MicrophoneChanged;
    // Event for provider share notifications
    public event EventHandler<string>? ProviderShareNotification;
    public event EventHandler? SystemPromptChanged;
    
    private void OnProviderChanged()
    {
        ProviderChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnMicrophoneChanged()
    {
        MicrophoneChanged?.Invoke(this, SelectedMicrophoneDeviceId);
    }

    public void MarkUnsavedChanges()
    {
        MarkSettingsChanged();
    }

    private void MarkSettingsChanged()
    {
        if (!HasUnsavedChanges)
        {
            if (_suppressSettingsChangeTracking)
            {
                return;
            }

            HasUnsavedChanges = true;
        }

        SaveCommand.NotifyCanExecuteChanged();
    }

    private void CompleteSettingsLoad()
    {
        _suppressSettingsChangeTracking = false;
        HasUnsavedChanges = false;
        SaveCommand.NotifyCanExecuteChanged();
    }

    private SettingsOperationResult RunSettingsStep(string flow, string operation, Action action)
    {
        AutomatonDebug.Log($"{flow}->[START] {operation}");
        SaveProgressMessage = $"Saving {operation}...";
        try
        {
            action();
            AutomatonDebug.Log($"{flow}->[OK] {operation}");
            return SettingsOperationResult.Success(flow, operation);
        }
        catch (Exception ex)
        {
            SaveProgressMessage = $"Failed: {operation}";
            AutomatonDebug.LogError($"{flow}->[FAILED] {operation}: {ex.Message}");
            return SettingsOperationResult.Failure(flow, operation, ex.Message, ex);
        }
    }

    private async Task<SettingsOperationResult> RunSettingsStepAsync(string flow, string operation, Func<Task> action)
    {
        AutomatonDebug.Log($"{flow}->[START] {operation}");
        SaveProgressMessage = $"Saving {operation}...";
        try
        {
            await action();
            AutomatonDebug.Log($"{flow}->[OK] {operation}");
            return SettingsOperationResult.Success(flow, operation);
        }
        catch (Exception ex)
        {
            SaveProgressMessage = $"Failed: {operation}";
            AutomatonDebug.LogError($"{flow}->[FAILED] {operation}: {ex.Message}");
            return SettingsOperationResult.Failure(flow, operation, ex.Message, ex);
        }
    }

    private SettingsOperationResult CheckSettingsResult(SettingsOperationResult result)
    {
        if (result.Succeeded)
        {
            return result;
        }

        StatusMessage = $"{result.Operation} failed: {result.ErrorMessage}";
        if (result.Exception != null)
        {
            AppErrorReporter.Report($"Settings error: {result.Operation}", result.Exception, StatusMessage);
        }
        else
        {
            AppErrorReporter.ReportMessage($"Settings error: {result.Operation}", StatusMessage, result.Flow);
        }

        return result;
    }

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty]
    private string _saveProgressMessage = string.Empty;

    [ObservableProperty]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    private string? _selectedProviderKey;

    [ObservableProperty]
    private ProviderItem? _selectedProvider;

    [ObservableProperty]
    private RoleItem? _selectedRole;

    [ObservableProperty]
    private string _configPath = string.Empty;

    [ObservableProperty]
    private string? _defaultProvider;

    [ObservableProperty]
    private string _selectedTheme = "Light";

    /// <summary>The global permission override: none, ask or all (see PermissionOverride).</summary>
    [ObservableProperty]
    private string _selectedPermissionOverride = PermissionOverride.None;

    public IReadOnlyList<string> AvailablePermissionOverrides => PermissionOverride.Choices;

    // Font settings
    [ObservableProperty]
    private string _selectedFontFamily = "Default (Segoe UI)";

    [ObservableProperty]
    private double _fontSize = 0;

    // Preview text for font selection
    public string FontPreviewText => "The quick brown fox jumps over the lazy dog. 0123456789";

    /// <summary>
    /// Resolved font family for preview (handles "Default (Segoe UI)" → "Segoe UI").
    /// </summary>
    public string PreviewFontFamily => SelectedFontFamily == "Default (Segoe UI)" ? "Segoe UI" : SelectedFontFamily;

    [ObservableProperty]
    private string _deviceId = string.Empty;

    [ObservableProperty]
    private string _deviceName = string.Empty;

    [ObservableProperty]
    private DevicePlatform _devicePlatform;

    [ObservableProperty]
    private ConnectionMode _selectedConnectionMode = ConnectionMode.None;

    [ObservableProperty]
    private string _sharedKey = string.Empty;

    [ObservableProperty]
    private int _masterPort = 8443;

    [ObservableProperty]
    private string _masterCertificateThumbprint = string.Empty;

    /// <summary>
    /// Serves the browser WebUI from the master's existing listener. Off by
    /// default - see <see cref="MasterConnectionSettings.WebUiEnabled"/>.
    /// </summary>
    [ObservableProperty]
    private bool _masterWebUiEnabled;

    /// <summary>
    /// The public address guest invite links start with (GUESTS.md), e.g.
    /// <c>https://relay.example.net</c>. Empty means this machine's own name and port.
    /// </summary>
    [ObservableProperty]
    private string _masterGuestLinkBase = string.Empty;

    /// <summary>Browsers currently signed in, shown next to the revoke button.</summary>
    [ObservableProperty]
    private string _webUiSessionSummary = string.Empty;

    // Optional: absent on heads that never serve a WebUI (Android), where the
    // revoke button simply has nothing to act on.
    private readonly WebUiSessionService? _webUiSessionService;

    [ObservableProperty]
    private string _slaveServer = string.Empty;

    [ObservableProperty]
    private int _slavePort = 8443;

    [ObservableProperty]
    private string _connectionRuntimeState = "Idle";

    [ObservableProperty]
    private string _connectionRuntimeMessage = "Connection mode is disabled.";

    [ObservableProperty]
    private string _connectionRuntimeEndpoint = string.Empty;

    [ObservableProperty]
    private bool _fullPermissionMode;

    [ObservableProperty]
    private string _systemPromptTemplate = Services.SystemPromptTemplate.Default;

    public string SystemPromptPlaceholderText => $"Placeholders: {Services.SystemPromptTemplate.AvailablePlaceholders}";

    [ObservableProperty]
    private string _dreamPromptTemplate = Services.DreamPromptTemplate.Default;

    [ObservableProperty]
    private string _directorSystemPrompt = DirectorConversationService.SystemPrompt;

    public string DreamPromptPlaceholderText =>
        "Injected when Dream mode is on. The LLM should use remember / get_conversation / " +
        "dream_list / dream_read / dream_write to curate mirrors of past conversations.";

    // Microphone settings
    [ObservableProperty]
    private MicrophoneDevice? _selectedMicrophoneDevice;

    [ObservableProperty]
    private string? _selectedMicrophoneDeviceId;

    // STT Provider settings
    [ObservableProperty]
    private SpeechToTextProviderInfo? _selectedSttProvider;

    // Whisper (local whisper-server) settings
    [ObservableProperty]
    private string _whisperServerUrl = WhisperOptions.DefaultServerUrl;

    [ObservableProperty]
    private double _whisperVadSensitivity = 0.5;

    [ObservableProperty]
    private int _whisperSilenceTimeoutMs = 900;

    [ObservableProperty]
    private int _whisperMinSpeechMs = 400;

    [ObservableProperty]
    private string _whisperPrompt = string.Empty;

    [ObservableProperty]
    private bool _whisperAutoSubmitOnSilence = true;

    [ObservableProperty]
    private int _whisperAutoSubmitSilenceMs = 2000;

    /// <summary>Whisper tuning is only meaningful when the Whisper provider is selected.</summary>
    public bool ShowWhisperSettings => SelectedSttProvider?.Provider == SpeechToTextProvider.Whisper;

    public ObservableCollection<SpeechToTextProviderInfo> AvailableSttProviders { get; } = new();

    // TTS Provider settings
    [ObservableProperty]
    private TextToSpeechProviderInfo? _selectedTtsProvider;

    [ObservableProperty]
    private string _selectedKittenTtsVoice = KittenTtsVoices.Default;

    [ObservableProperty]
    private float _ttsVolume = 1.0f;

    [ObservableProperty]
    private float _ttsRate = 1.0f;

    public ObservableCollection<TextToSpeechProviderInfo> AvailableTtsProviders { get; } = new();

    public IReadOnlyList<string> AvailableKittenTtsVoices { get; } = KittenTtsVoices.All;

    public bool ShowKittenTtsSettings =>
        SelectedTtsProvider?.Provider == TextToSpeechProvider.KittenTts;

    // Event to notify when TTS settings change
    public event EventHandler? TextToSpeechChanged;

    public ObservableCollection<ProviderItem> Providers { get; } = new();
    public ObservableCollection<RoleItem> Roles { get; } = new();
    public ObservableCollection<MicrophoneDevice> MicrophoneDevices { get; } = new();

    // Available themes for the dropdown
    public IReadOnlyList<string> AvailableThemes { get; } = new[]
    {
        "Light",
        "Dark",
        "Sunshine",
        "Grape",
        "Rose",
        "Forest",
        "Ocean",
        "Ember",
        "Mint",
        "Slate",
        "Sakura",
        "Midnight"
    };

    // Available fonts for the dropdown
    public IReadOnlyList<string> AvailableFonts { get; } = new[]
    {
        "Default (Segoe UI)",
        "Segoe UI",
        "Consolas",
        "Arial",
        "Arial Narrow",
        "Calibri",
        "Cambria",
        "Comic Sans MS",
        "Courier New",
        "Georgia",
        "Impact",
        "Lucida Console",
        "Lucida Sans Unicode",
        "Palatino Linotype",
        "Segoe Print",
        "Segoe Script",
        "Tahoma",
        "Times New Roman",
        "Trebuchet MS",
        "Verdana",
        "Webdings",
        "Wingdings"
    };

    // Fixed provider types - can be extended in the future
    private static readonly IReadOnlyList<string> _providerTypes = new[]
    {
        Automaton.Core.Models.ProviderTypes.OpenAICompatible,
        Automaton.Core.Models.ProviderTypes.OpenAIResponses
        // Future: "anthropic", "google", etc.
    };

    public IReadOnlyList<string> ProviderTypes => _providerTypes;

    public IReadOnlyList<RoleInvocationOption> AvailableRoleInvocationModes { get; } = new[]
    {
        new RoleInvocationOption(AgentInvocationMode.Manual, "Manual only"),
        new RoleInvocationOption(AgentInvocationMode.AfterEachTurn, "After each turn"),
        new RoleInvocationOption(AgentInvocationMode.WhenPendingChangesExist, "When pending changes exist"),
        new RoleInvocationOption(AgentInvocationMode.WhenGoalWorkIsMarkedDone, "When a goal task is marked done")
    };

    public IReadOnlyList<ConnectionMode> AvailableConnectionModes { get; } = new[]
    {
        ConnectionMode.None,
        ConnectionMode.Master,
        ConnectionMode.Slave
    };

    public bool IsDesktopPlatform => DevicePlatform == DevicePlatform.Desktop;
    public bool CanEnableMasterMode => IsDesktopPlatform;
    public bool IsSlaveMode => SelectedConnectionMode == ConnectionMode.Slave;
    public bool IsMasterMode => SelectedConnectionMode == ConnectionMode.Master;
    public bool ShowProviderSettings => true;
    public bool CanGenerateMasterCertificate => IsMasterMode && CanEnableMasterMode && _masterCertificateService != null;
    public bool HasConnectionEndpoint => !string.IsNullOrWhiteSpace(ConnectionRuntimeEndpoint);
    public bool ShowPermissionModeSetting => IsDesktopPlatform;
    public bool CanDeleteSelectedProvider => SelectedProvider != null && Providers.Count > 1;
    public bool CanDeleteSelectedRole => SelectedRole != null;

    // Syslog settings
    [ObservableProperty]
    private bool _syslogEnabled;

    [ObservableProperty]
    private string _syslogServerIp = string.Empty;

    [ObservableProperty]
    private string _syslogServerPortText = "514";

    [ObservableProperty]
    private string _syslogMinimumSeverity = "Debug";

    [ObservableProperty]
    private bool _syslogAsyncLogging = true;

    [ObservableProperty]
    private bool _syslogIncludeTimestamp = true;

    [ObservableProperty]
    private bool _syslogIncludeSeverity = true;

    [ObservableProperty]
    private bool _syslogIncludeHostname = true;

    [ObservableProperty]
    private bool _syslogIncludeThreadId = true;

    // Available syslog severity levels
    public IReadOnlyList<string> AvailableSyslogSeverities { get; } = new[]
    {
        "Debug",
        "Info",
        "Warn",
        "Error",
        "Alert",
        "Critical",
        "Emergency"
    };

    // Syslog validation error messages
    [ObservableProperty]
    private string? _syslogServerIpError;

    [ObservableProperty]
    private string? _syslogServerPortError;

    // Helper to check if syslog settings have validation errors
    public bool HasSyslogErrors => !string.IsNullOrEmpty(SyslogServerIpError) || !string.IsNullOrEmpty(SyslogServerPortError);

    public SettingsViewModel(
        IConfigService configService,
        SettingsService settingsService,
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        IConnectionRuntimeCoordinator? connectionRuntimeCoordinator,
        IMasterCertificateService? masterCertificateService = null,
        RemoteSessionService? remoteSessionService = null,
        WebUiSessionService? webUiSessionService = null)
    {
        _configService = configService;
        Assertions.AssertNotNull(_configService, "configService");
        _settingsService = settingsService;
        _deviceIdentityService = deviceIdentityService;
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _connectionRuntimeCoordinator = connectionRuntimeCoordinator;
        _masterCertificateService = masterCertificateService;
        _remoteSessionService = remoteSessionService;
        _webUiSessionService = webUiSessionService;
        _suppressSettingsChangeTracking = true;
        try
        {
            CheckSettingsResult(LoadInitialSettingsState());
            CheckSettingsResult(LoadDeviceIdentity());
            CheckSettingsResult(LoadConnectionSettings());
            CheckSettingsResult(LoadProviders());
            CheckSettingsResult(LoadRoles());
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[DIRECTOR_MODEL]->[LOADING]", "Load the Director model", LoadDirectorModelSettings));
            CheckSettingsResult(LoadMcpServers());
            CheckSettingsResult(LoadMicrophoneDevices());
            CheckSettingsResult(LoadSttProviders());
            CheckSettingsResult(LoadTtsProviders());
            CheckSettingsResult(LoadSyslogSettings());
            CheckSettingsResult(LoadVpsSettings());
            CheckSettingsResult(LoadGroupChatSettings());
            CheckSettingsResult(LoadConnectionRuntimeStatus());
        }
        finally
        {
            CompleteSettingsLoad();
        }
        _connectionRuntimeStatusService.StatusChanged += OnConnectionRuntimeStatusChanged;
        
        // Subscribe to provider share events
        if (_remoteSessionService != null)
        {
            _remoteSessionService.ProviderShareReceived += OnProviderShareReceived;
        }
    }

    private SettingsOperationResult LoadInitialSettingsState()
    {
        return RunSettingsStep("[SETTINGS]->[CORE]->[LOADING]", "Load persisted settings state", () =>
        {
            _config = _configService.LoadOrCreateConfig();
            _appSettings = _settingsService.LoadSettings();
            _deviceIdentity = _deviceIdentityService.LoadOrCreate();
            _connectionConfig = _connectionConfigService.LoadOrCreate();
            ConfigPath = _configService.GetConfigPath();
            DefaultProvider = _config.DefaultProvider;
            SelectedTheme = _config.Theme;
            SelectedPermissionOverride = PermissionOverride.Normalize(_config.PermissionOverride);
            LoadLiveVoiceSettings();
            SelectedFontFamily = !string.IsNullOrEmpty(_appSettings.FontFamily)
                ? _appSettings.FontFamily
                : "Default (Segoe UI)";
            FontSize = _appSettings.FontSize > 0 ? _appSettings.FontSize : 0;
            SelectedMicrophoneDeviceId = _appSettings.MicrophoneDeviceId;
            FullPermissionMode = _appSettings.FullPermissionMode;
            SystemPromptTemplate = string.IsNullOrWhiteSpace(_appSettings.SystemPromptTemplate)
                ? Services.SystemPromptTemplate.Default
                : _appSettings.SystemPromptTemplate;
            DreamPromptTemplate = string.IsNullOrWhiteSpace(_appSettings.DreamPromptTemplate)
                ? Services.DreamPromptTemplate.Default
                : _appSettings.DreamPromptTemplate;
            DirectorSystemPrompt = string.IsNullOrWhiteSpace(_config.Director.SystemPrompt)
                ? DirectorConversationService.SystemPrompt
                : _config.Director.SystemPrompt;
        });
    }
}

