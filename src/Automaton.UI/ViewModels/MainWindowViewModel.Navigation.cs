using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.ModelStudio;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // INITIALIZATION AND MENU HANDLING METHODS
    // ============================================================================

        private async Task RegisterToolsAsync()
        {
            if (_toolRegistry == null || _serviceProvider == null) return;

            var tools = _serviceProvider.GetServices<ITool>();
            foreach (var tool in tools)
            {
                await _toolRegistry.RegisterAsync(tool);
            }
        }

        /// <summary>
        /// Connects every enabled MCP server from config.json and registers their tools.
        /// Runs in the background so a slow/dead server never delays app startup; called
        /// again after the Settings page saves MCP changes (the manager diffs the config).
        /// </summary>
        private void StartMcpServersInBackground()
        {
            var mcpManager = _serviceProvider?.GetService<Automaton.Mcp.Integration.McpConnectionManager>();
            if (mcpManager == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel.StartMcpServersInBackground] No MCP connection manager registered on this platform; skipping");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await mcpManager.ApplyConfigurationAsync();
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[MainWindowViewModel.StartMcpServersInBackground] Failed to apply MCP configuration: {ex.Message}");
                }
            });
        }

        private void OnMcpServersChanged(object? sender, EventArgs e)
        {
            AutomatonDebug.Log("[MainWindowViewModel.OnMcpServersChanged] MCP settings saved; reapplying configuration");
            StartMcpServersInBackground();
        }

        private async Task InitializeServicesAsync()
        {
            try
            {
                _aiProvider = _serviceProvider!.GetRequiredService<IAIProvider>();
                _toolRegistry = _serviceProvider!.GetRequiredService<IToolRegistry>();
                _automatonControlService = _serviceProvider!.GetRequiredService<IAutomatonControlService>();
                Automaton.Core.Services.Goals.GoalTrackingService.LoopStopped -= OnAutomatonLoopStopped;
                Automaton.Core.Services.Goals.GoalTrackingService.LoopStopped += OnAutomatonLoopStopped;
                _dreamControlService = _serviceProvider!.GetRequiredService<IDreamControlService>();
                // Search indexing is started by the desktop application itself
                // (App.StartSearchIndexer), where the first reconciliation pass replaces the old
                // empty-index rebuild. The service here is only for reads.
                ConversationSearchService.Initialize();

                await RegisterToolsAsync();

                StartMcpServersInBackground();

                InitializeInbox();

                IsConnected = true;
                StatusText = "Ready";
                ModelName = $"Model: {_llmConfig?.Model ?? "unknown"}";

                // Update context usage display
                UpdateContextUsage();
                UpdateAutomationLoopTimerState();

                AutomatonDebug.Log("[InitializeServices] Workspace chat preload disabled; startup now restores only concrete project or remote selections.");
            }
            catch (Exception ex)
            {
                IsConnected = false;
                StatusText = "Connection failed";
                var errorMessage = $"Failed to initialize: {ex.Message}\n\n--- Stack Trace ---\n{ex.StackTrace}";
                Messages.Add(ChatMessage.ErrorMessage(errorMessage));
            }
        }

        private void ApplyLoadedUiState(AppSettings settings)
        {
            IsMultiline = settings.IsMultiline;
            _fullPermissionMode = settings.FullPermissionMode;
            OnPropertyChanged(nameof(IsFullPermissionMode));
            OnPropertyChanged(nameof(PermissionModeLabel));

            _lastExpandedSidebarWidth = settings.LastExpandedSidebarWidth > 0
                ? settings.LastExpandedSidebarWidth
                : (settings.SidebarWidth > 0 ? settings.SidebarWidth : 220);

            if (settings.IsPaneOpen)
            {
                _sidebarWidth = _lastExpandedSidebarWidth;
                SidebarWidth = _lastExpandedSidebarWidth;
            }
            else
            {
                _sidebarWidth = 0;
                SidebarWidth = 0;
                IsPaneOpen = false;
            }

            AutomatonDebug.Log($"[MainWindowViewModel] Restored sidebar width: {SidebarWidth}, last expanded: {_lastExpandedSidebarWidth}, open: {IsPaneOpen}");

            _savedSelectedMenuItemKey = settings.SelectedMenuItemKey;
            _savedSelectedViewType = settings.SelectedViewType;
            _savedSelectedProjectId = settings.SelectedProjectId;
            _savedSelectedThreadId = settings.SelectedThreadId;

            if (string.Equals(_savedSelectedViewType, "Chat", StringComparison.Ordinal) ||
                string.Equals(_savedSelectedMenuItemKey, "selection:root:Chat", StringComparison.Ordinal))
            {
                _savedSelectedMenuItemKey = null;
                _savedSelectedViewType = null;
                _savedSelectedProjectId = null;
                _savedSelectedThreadId = null;
            }

            AutomatonDebug.Log($"[MainWindowViewModel] Saved selection: key={_savedSelectedMenuItemKey}, {_savedSelectedViewType}, project={_savedSelectedProjectId}, thread={_savedSelectedThreadId}");

            RebuildProjectsMenu();

            if (settings.ExpandedMenuItems.Count > 0)
            {
                _savedExpandedMenuItems = new Dictionary<string, bool>(settings.ExpandedMenuItems);
                AutomatonDebug.Log($"[MainWindowViewModel] Loaded {_savedExpandedMenuItems.Count} expanded menu item states:");
                foreach (var kvp in _savedExpandedMenuItems)
                {
                    AutomatonDebug.Log($"  {kvp.Key} = {kvp.Value}");
                }
            }

            if (settings.SpeechToTextProvider.HasValue)
            {
                VoiceRecognitionServiceFactory.SetProvider(settings.SpeechToTextProvider.Value);
                AutomatonDebug.Log($"[MainWindowViewModel] Using saved STT provider: {settings.SpeechToTextProvider}");
            }

            VoiceRecognitionServiceFactory.SetWhisperOptions(new WhisperOptions
            {
                ServerUrl = string.IsNullOrWhiteSpace(settings.WhisperServerUrl)
                    ? WhisperOptions.DefaultServerUrl
                    : settings.WhisperServerUrl,
                VadSensitivity = settings.WhisperVadSensitivity,
                SilenceTimeoutMs = settings.WhisperSilenceTimeoutMs,
                MinSpeechMs = settings.WhisperMinSpeechMs,
                Prompt = settings.WhisperPrompt,
                AutoSubmitOnSilence = settings.WhisperAutoSubmitOnSilence,
                AutoSubmitSilenceMs = settings.WhisperAutoSubmitSilenceMs
            });

            // The composer takes the microphone at startup and holds it until the
            // Voice Director takes it. A denied lease means something else already owns
            // the device - dictation is unavailable until it lets go.
            _savedMicrophoneDeviceId = settings.MicrophoneDeviceId;
            _voiceRecognitionService = AcquireComposerMicrophone();

            InitializeTextToSpeechService(settings);
            InitializeChatFont(settings);
        }

        /// <summary>
        /// Takes the microphone for the chat composer and wires the dictation handlers.
        /// Returns null when another owner (the Voice Director) holds it.
        ///
        /// Called at startup and again whenever dictation is used after the Director
        /// has handed the device back, because a revoked lease is inert and cannot
        /// simply be reused.
        /// </summary>
        private MicrophoneLease? AcquireComposerMicrophone()
        {
            AutomatonDebug.Log("[MainWindowViewModel] AcquireComposerMicrophone - entry");

            var lease = MicrophoneArbiter.Instance.TryAcquire(MicrophoneOwner.Composer);
            if (lease == null)
            {
                AutomatonDebug.LogWarning($"[MainWindowViewModel] AcquireComposerMicrophone - exit, held by {MicrophoneArbiter.Instance.CurrentOwner}");
                return null;
            }

            lease.TextRecognized += OnVoiceTextRecognized;
            lease.ListeningStateChanged += OnVoiceListeningStateChanged;
            lease.AudioLevelChanged += OnVoiceAudioLevelChanged;
            lease.VoiceStatusChanged += OnVoiceStatusChanged;
            lease.SpeechEndedAfterSilence += OnSpeechEndedAfterSilence;

            if (!string.IsNullOrEmpty(_savedMicrophoneDeviceId))
            {
                lease.SelectedDeviceId = _savedMicrophoneDeviceId;
                AutomatonDebug.Log($"[MainWindowViewModel] Applied saved microphone device: {_savedMicrophoneDeviceId}");
            }

            AutomatonDebug.Log("[MainWindowViewModel] AcquireComposerMicrophone - exit, granted");
            return lease;
        }

        private async Task InitializeUiStateAsync()
        {
            if (_settingsService == null)
            {
                return;
            }

            // Input history is now per-chat and loads lazily with each chat (see
            // GetInputHistoryStore in MainWindowViewModel.History.cs), so startup only
            // restores settings.
            var settings = await Task.Run(() => _settingsService.LoadSettings());

            await Dispatcher.UIThread.InvokeAsync(() => ApplyLoadedUiState(settings));
        }

        private void InitializeAutomationLoopTimer()
        {
            _automationLoopTimer.Interval = TimeSpan.FromSeconds(1);
            _automationLoopTimer.Tick -= OnAutomationLoopTimerTick;
            _automationLoopTimer.Tick += OnAutomationLoopTimerTick;
            UpdateAutomationLoopTimerState();
        }

        private void InitializeDreamLoopTimer()
        {
            _dreamLoopTimer.Interval = TimeSpan.FromSeconds(1);
            _dreamLoopTimer.Tick -= OnDreamLoopTimerTick;
            _dreamLoopTimer.Tick += OnDreamLoopTimerTick;
            UpdateDreamLoopTimerState();
        }

        private async Task ReloadProviderAsync()
        {
            try
            {
                if (_serviceProvider == null) return;

                if (_currentChatSession != null)
                {
                    await EnsureChatModelAppliedAsync(_currentChatSession, updateStatusText: true);
                }
                else
                {
                    var configService = _serviceProvider.GetRequiredService<Core.Services.IConfigService>();
                    var config = configService.LoadOrCreateConfig();
                    var selection = ResolveDefaultChatModelSelection(config);
                    var providerFactory = _serviceProvider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
                    _aiProvider = providerFactory.CreateProvider(selection.ProviderKey, selection.ProviderConfig);

                    if (_llmConfig != null)
                    {
                        _llmConfig.Model = selection.ModelId;
                        _llmConfig.Provider = selection.ProviderKey;
                        _llmConfig.ContextLimitTokens = selection.ProviderConfig.MaxContextTokens ?? config.Llm.ContextLimitTokens;
                        _compressionSettings = BuildCompressionSettings(_llmConfig, selection.ProviderConfig);
                    }

                    ModelName = "Model: " + selection.ModelId;
                    StatusText = "Provider switched to: " + selection.ProviderKey;
                }

                UpdateContextUsage();

                AutomatonDebug.Log("[MainWindowViewModel] Provider reloaded: " + (_llmConfig?.Provider ?? "N/A") + ", Model: " + (_llmConfig?.Model ?? "N/A"));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError("[MainWindowViewModel] Error reloading provider: " + ex.Message);
                StatusText = "Error reloading provider: " + ex.Message;
            }
        }

        private async Task ApplySelectedChatModelOverrideAsync(ChatSessionState session)
        {
            if (await EnsureChatModelAppliedAsync(session, updateStatusText: true))
            {
                await SaveConversationStateAsync(session, updateMetadata: false);
            }
        }

        private void UpdateDisplayedModelName(ChatSessionState? session, IReadOnlyList<ChatModelOption>? options = null)
        {
            if (session == null)
            {
                return;
            }

            // What actually answered wins over what was asked for. Without this the
            // label is only ever a readback of the request, which is how a chat sat
            // there reading "llamacpp: qwen3.6" while another provider served it.
            if (!string.IsNullOrWhiteSpace(session.ResolvedModelId))
            {
                var resolved = string.IsNullOrWhiteSpace(session.ResolvedProviderKey)
                    ? session.ResolvedModelId
                    : ConversationModelResolver.FormatProviderLabel(session.ResolvedProviderKey!, session.ResolvedModelId!);

                ModelName = string.IsNullOrWhiteSpace(session.ModelSubstitutionReason)
                    ? $"Model: {resolved}"
                    : $"Model: {resolved} (substituted)";

                AutomatonDebug.Log($"[MainWindowViewModel] {nameof(UpdateDisplayedModelName)}: showing host-resolved {resolved}{(session.ModelSubstitutionReason == null ? string.Empty : $" - {session.ModelSubstitutionReason}")}");
                return;
            }

            var effectiveOptions = options ?? AvailableChatModels.ToList();
            var selectedOption = ResolveSelectedChatModelOption(session, effectiveOptions);
            if (selectedOption != null)
            {
                // The default entry keeps its "Default (...)" wrapper. Stripping it
                // rendered the default identically to a pinned choice of the same
                // provider, so a chat following the default looked pinned to whatever
                // the default happened to be when you last looked.
                ModelName = $"Model: {(selectedOption.IsDefault ? selectedOption.Label : selectedOption.ModelId)}";
                return;
            }

            if (!string.IsNullOrWhiteSpace(session.SelectedModelId))
            {
                ModelName = $"Model: {session.SelectedModelId} (requested; not yet confirmed by the host)";
            }
        }

        private void ClearChatModelOptions()
        {
            _suppressChatModelChange = true;
            SelectedChatModel = null;
            AvailableChatModels.Clear();
            _suppressChatModelChange = false;
            OnPropertyChanged(nameof(CanSelectChatModel));
        }

        private void RefreshChatModelOptions(ChatSessionState? session)
        {
            var options = new List<ChatModelOption>();
            if (session != null)
            {
                if (session.IsRemoteConversation && session.RemoteAvailableModels.Count > 0)
                {
                    options = session.RemoteAvailableModels.ToList();
                }
                else if (session.IsRemoteConversation && !string.IsNullOrWhiteSpace(session.SelectedModelId))
                {
                    // The host has not sent its model list yet, so this is the stored
                    // request and nothing more. Labelled as such: it is not known to
                    // exist on the host, and presenting it as a live option is how a
                    // chat offered a model the host had never heard of.
                    AutomatonDebug.LogWarning(
                        $"[MainWindowViewModel] {nameof(RefreshChatModelOptions)}: no model list from the host yet for {session.Key}; showing the stored request {session.SelectedProviderKey ?? "(default)"}:{session.SelectedModelId} unconfirmed");

                    options.Add(new ChatModelOption(
                        string.IsNullOrWhiteSpace(session.SelectedProviderKey) ? null : session.SelectedProviderKey,
                        session.SelectedModelId,
                        (string.IsNullOrWhiteSpace(session.SelectedProviderKey)
                            ? session.SelectedModelId
                            : ConversationModelResolver.FormatProviderLabel(session.SelectedProviderKey!, session.SelectedModelId!))
                        + " (unconfirmed)",
                        string.IsNullOrWhiteSpace(session.SelectedProviderKey)));
                }
                else
                {
                    var config = LoadCurrentAppConfig();
                    if (config != null && config.Providers.Values.Any(provider => provider.Enabled))
                    {
                        options = BuildChatModelOptions(config);
                    }
                }
            }

            _suppressChatModelChange = true;
            SelectedChatModel = null;
            AvailableChatModels.Clear();
            foreach (var option in options)
            {
                AvailableChatModels.Add(option);
            }

            SelectedChatModel = session == null
                ? null
                : ResolveSelectedChatModelOption(session, options);
            _suppressChatModelChange = false;
            UpdateDisplayedModelName(session, options);
            OnPropertyChanged(nameof(CanSelectChatModel));
        }

        private static string ResolveProviderModelId(AppConfig config, string providerKey, ProviderConfig providerConfig)
        {
            return ConversationModelResolver.ResolveProviderModelId(config, providerKey, providerConfig);
        }

        private async void OnRemoteProjectThreadSelected(object? sender, ProjectThreadSelectionEventArgs e)
        {
            try
            {
                await OpenRemoteProjectThreadFromProjectAsync(e.Project, e.Thread);
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to switch remote threads: {ex.Message}");
            }
        }

        private async void OnProjectThreadSelected(object? sender, ProjectThreadSelectionEventArgs e)
        {
            try
            {
                // Bind the host here rather than only in SwitchToProjectThreadAsync: the
                // menu-selection branch below returns without calling it, so a newly
                // created headless thread would otherwise never get a host.
                await EnsureHeadlessHostForThreadAsync(e.Project, e.Thread);

                var threadMenuItem = FindProjectThreadMenuItem(e.Project, e.Thread);
                if (threadMenuItem != null && !ReferenceEquals(SelectedMenuItem, threadMenuItem))
                {
                    SelectMenuItem(threadMenuItem, suppressNavigation: false);
                    return;
                }

                await SwitchToProjectThreadAsync(e.Project, e.Thread);
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to switch threads: {ex.Message}");
            }
        }

        private async Task HandleSelectedMenuItemChangedAsync(MenuItemModel? item)
        {
            if (item == null)
            {
                return;
            }

            if (item.ViewType == "Welcome")
            {
                foreach (var menuItem in EnumerateMenuItems(MenuItems))
                {
                    menuItem.IsSelected = ReferenceEquals(menuItem, item);
                }

                StatusText = "Ready";
                ActiveProjectName = "Welcome";
                ActiveThreadName = "Start Here";
                ActiveConversationPath = _workingDirectory;
                return;
            }

            foreach (var menuItem in EnumerateMenuItems(MenuItems))
            {
                menuItem.IsSelected = ReferenceEquals(menuItem, item);
            }

            if (item.ViewType == "Settings" && SettingsViewModel == null && _serviceProvider != null)
            {
                var configService = _serviceProvider.GetRequiredService<Core.Services.IConfigService>();
                var settingsService = _serviceProvider.GetRequiredService<Services.SettingsService>();
                var deviceIdentityService = _serviceProvider.GetRequiredService<Core.Services.DeviceIdentityService>();
                var connectionConfigService = _serviceProvider.GetRequiredService<Core.Services.ConnectionConfigService>();
                var connectionRuntimeStatusService = _serviceProvider.GetRequiredService<Core.Services.ConnectionRuntimeStatusService>();
                var connectionRuntimeCoordinator = _serviceProvider.GetService<Core.Services.IConnectionRuntimeCoordinator>();
                var masterCertificateService = _serviceProvider.GetService<Core.Services.IMasterCertificateService>();
                var remoteSessionService = _serviceProvider.GetService<Core.Services.RemoteSessionService>();
                // Optional: only the desktop head registers it, and only there can
                // browsers be signed in to revoke.
                var webUiSessionService = _serviceProvider.GetService<Core.Services.WebUi.WebUiSessionService>();
                SettingsViewModel = new SettingsViewModel(
                    configService,
                    settingsService,
                    deviceIdentityService,
                    connectionConfigService,
                    connectionRuntimeStatusService,
                    connectionRuntimeCoordinator,
                    masterCertificateService,
                    remoteSessionService,
                    webUiSessionService);
                SettingsViewModel.McpConnectionManager = _serviceProvider.GetService<Automaton.Mcp.Integration.McpConnectionManager>();
                SettingsViewModel.ProviderChanged += OnProviderChanged;
                SettingsViewModel.McpServersChanged += OnMcpServersChanged;
                SettingsViewModel.SystemPromptChanged += OnSystemPromptChanged;
                SettingsViewModel.MicrophoneChanged += OnMicrophoneChanged;
                SettingsViewModel.TextToSpeechChanged += OnTextToSpeechChanged;
                SettingsViewModel.ProviderShareNotification += OnProviderShareNotification;
            }

            // Goals are now per-project only, so GoalsViewModel is initialized when a project is selected
            // See line ~356 for project-specific initialization

            switch (item.ViewType)
            {
                case "DeviceDetails":
                    if (item.Device == null)
                    {
                        // Invalid state: DeviceDetails view without a device, return to Welcome
                        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
                        return;
                    }
                    if (item.Device != null)
                    {
                        StatusText = $"Device: {item.Device.DeviceName} ({item.Device.Role}, {item.Device.Status})";
                        ActiveProjectName = item.Device.DeviceName;
                        ActiveThreadName = "Device Details";
                        ActiveConversationPath = item.Device.DeviceId;
                    }
                    break;
                case "Device":
                    if (item.Device == null)
                    {
                        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
                        return;
                    }
                    if (item.Device != null)
                    {
                        StatusText = $"Device: {item.Device.DeviceName} ({item.Device.Role}, {item.Device.Status})";
                        if (_serviceProvider != null)
                        {
                            DeviceSessionViewModel ??= new DeviceSessionViewModel(_serviceProvider.GetRequiredService<RemoteSessionService>());
                            DeviceSessionViewModel.SelectDevice(item.Device);
                            if (!string.IsNullOrWhiteSpace(item.RemoteCommand))
                            {
                                DeviceSessionViewModel.ExecuteRemoteCommand(item.RemoteCommand);
                            }
                        }
                    }
                    break;
                case "RemoteConversation":
                    if (item.Device == null || string.IsNullOrWhiteSpace(item.RemoteThreadId))
                    {
                        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
                        return;
                    }
                    if (_serviceProvider != null)
                    {
                        await SwitchToRemoteConversationAsync(item.Device, item.RemoteThreadId, item.Label);
                    }
                    break;
                case "DeviceInfo":
                    if (item.Device == null)
                    {
                        SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
                        return;
                    }
                    await ShowRemoteProjectBrowserAsync(item);
                    break;
                case "Chat":
                    await SwitchToWelcomeAsync(selectMenuItem: false);
                    break;
                case "ProjectThread":
                    if (item.Project != null && item.Thread != null)
                    {
                        await SwitchToProjectThreadAsync(item.Project, item.Thread);
                    }
                    break;
                case "GoalsProject":
                    if (item.Project != null)
                    {
                        // Initialize or switch to project-specific goals
                        if (GoalsViewModel == null)
                        {
                            GoalsViewModel = new GoalsViewModel();
                            GoalsViewModel.GoalsChanged += OnGoalsChanged;
                            GoalsViewModel.WorkOnGoalRequested += OnWorkOnGoalRequested;
                        }
                        GoalsViewModel.InitializeForProjectAsync(_workingDirectory, item.Project.Id, item.Project.Name).FireAndForget();
                        StatusText = $"Goals: {item.Project.Name}";
                    }
                    break;
                case "Goals":
                    // Workspace-level goals (view type is "Goals")
                    if (GoalsViewModel == null)
                    {
                        GoalsViewModel = new GoalsViewModel();
                        GoalsViewModel.GoalsChanged += OnGoalsChanged;
                        GoalsViewModel.WorkOnGoalRequested += OnWorkOnGoalRequested;
                    }
                    GoalsViewModel.InitializeForProjectAsync(_workingDirectory, _activeProject?.Id ?? string.Empty, _activeProject?.Name ?? "Workspace").FireAndForget();
                    StatusText = "Goals";
                    break;
                case "Calendar":
                case "CalendarProject":
                    if (CalendarViewModel == null)
                    {
                        CalendarViewModel = new CalendarViewModel();
                        CalendarViewModel.OpenWatchSessionRequested += OnInboxOpenSourceRequested;
                        CalendarViewModel.OpenTaskSessionRequested += OnInboxOpenSourceRequested;
                        CalendarViewModel.AttachScheduler(
                            _serviceProvider?.GetService<CalendarSchedulerService>());
                    }
                    CalendarViewModel.SetDefaultThread(_currentChatSession?.PersistencePath);
                    // Calendar is workspace-wide; project is optional (legacy path).
                    CalendarViewModel.InitializeForProjectAsync(
                        _workingDirectory,
                        item.Project?.Id ?? string.Empty,
                        item.Project?.Name ?? "Calendar").FireAndForget();
                    StatusText = item.Project != null ? $"Calendar: {item.Project.Name}" : "Calendar";
                    break;
                case "Inbox":
                    InitializeInbox();
                    InboxViewModel?.LoadAsync().FireAndForget();
                    StatusText = "Inbox";
                    break;
                case "GroupChat":
                    InitializeGroupChat();
                    GroupChatViewModel?.LoadAsync().FireAndForget();
                    StatusText = "Group chat";
                    break;
                case "Director":
                    InitializeDirector();
                    DirectorViewModel?.LoadAsync().FireAndForget();
                    StatusText = "Director";
                    RefreshSummaryNodes();
                    break;
                case SummariesViewType:
                    ShowSummaries(item);
                    break;
                case "Models":
                    InitializeModelStudio();
                    StatusText = "Models";
                    break;
                case "Music":
                    InitializeMusic();
                    MusicViewModel?.LoadAsync().FireAndForget();
                    StatusText = "Music";
                    break;
                case "Images":
                    InitializeImages();
                    ImagesViewModel?.LoadAsync().FireAndForget();
                    StatusText = "Images";
                    break;
                case "FilesProject":
                    if (item.Project != null)
                    {
                        // Initialize or switch to project-specific files
                        if (FilesViewModel == null)
                        {
                            FilesViewModel = new FilesViewModel();
                        }
                        FilesViewModel.InitializeForProjectAsync(_workingDirectory, item.Project.Id, item.Project.Name).FireAndForget();
                        StatusText = $"Files: {item.Project.Name}";
                    }
                    break;
                case "ToolsProject":
                    if (item.Project != null)
                    {
                        // Initialize or switch to project-specific tools
                        if (ToolsViewModel == null)
                        {
                            ToolsViewModel = new ToolsViewModel();
                        }
                        ToolsViewModel.InitializeForProjectAsync(_workingDirectory, item.Project.Id, item.Project.Name).FireAndForget();
                        StatusText = $"Tools: {item.Project.Name}";
                    }
                    break;
                default:
                    if (item.ViewType == "Projects")
                    {
                        // Set the selected project in ProjectsViewModel to show only that project
                        if (ProjectsViewModel != null)
                        {
                            ProjectsViewModel.SelectedProject = item.Project;
                        }
                        StatusText = item.Project != null
                            ? $"Project: {item.Project.Name}"
                            : $"View: Projects";
                    }
                    else
                    {
                        StatusText = $"View: {item.ViewType}";
                    }
                    break;
            }
        }

        /// <summary>
        /// Builds the Director's roster view on first use, and connects it to the voice
        /// loop so the toggle, status line and transcript all reflect the same session.
        /// </summary>
        private void InitializeDirector()
        {
            if (DirectorViewModel != null)
            {
                return;
            }

            if (_serviceProvider == null)
            {
                AutomatonDebug.LogWarning("[MainWindowViewModel] InitializeDirector - no service provider");
                return;
            }

            var goals = _serviceProvider.GetService<DirectorGoalService>();
            var director = _serviceProvider.GetService<VoiceDirectorService>();
            var conversation = _serviceProvider.GetService<Automaton.AI.Director.DirectorConversationService>();

            if (goals == null || director == null || conversation == null)
            {
                AutomatonDebug.LogWarning("[MainWindowViewModel] InitializeDirector - director services unavailable");
                return;
            }

            var loop = EnsureDirectorVoiceLoop();
            var viewModel = new DirectorViewModel(
                goals,
                director,
                conversation,
                ToggleDirector,
                text =>
                {
                    if (loop != null
                        && !string.Equals(loop.RecognitionBuffer, text, StringComparison.Ordinal))
                    {
                        loop.SetRecognitionBuffer(text);
                    }
                },
                () => loop?.SendRecognitionBuffer(),
                () => loop?.ClearRecognitionBuffer());
            viewModel.OpenWorkerSessionRequested += stateId => OpenWorkerConversationAsync(stateId).FireAndForget();
            viewModel.IsDirectorActive = IsDirectorActive;
            viewModel.DirectorStatusText = DirectorStatusText;
            viewModel.InitialiseAudioDevices(_serviceProvider.GetService<Automaton.Core.Services.IConfigService>());
            viewModel.InitialiseWorkerLimit(_serviceProvider.GetService<Automaton.Core.Services.IConfigService>());

            DirectorViewModel = viewModel;

            // The loop may already be running - starting the Director does not require
            // this view to have been opened first.
            if (loop != null)
            {
                viewModel.VoiceMessageBuffer = loop.RecognitionBuffer;
                loop.RecognitionBufferChanged += text =>
                    Dispatcher.UIThread.Post(() => viewModel.VoiceMessageBuffer = text);
                loop.Heard += text => viewModel.AppendTranscript("You", text);
                loop.Ignored += _ => viewModel.AppendTranscript("Filter", "Text ignored");
                loop.Said += text => viewModel.AppendTranscript("Director", text);
            }

            viewModel.LoadAsync().FireAndForget();
        }

        /// <summary>Builds the Group chat page on first navigation (MULTICHAT.md §7).</summary>
        private void InitializeGroupChat()
        {
            if (GroupChatViewModel != null)
            {
                return;
            }

            AutomatonDebug.Log("[GROUPCHAT] MainWindowViewModel.InitializeGroupChat: building the page");
            GroupChatViewModel = new GroupChatViewModel(
                _serviceProvider?.GetService<Automaton.Core.Services.GroupChat.GroupChatService>(),
                _serviceProvider?.GetService<Automaton.Core.Services.GroupChat.IGroupMcpEndpoint>(),
                () => _serviceProvider?.GetService<Automaton.Core.Services.IConfigService>()?.LoadOrCreateConfig());
        }

        private void InitializeInbox()
        {
            if (InboxViewModel != null)
            {
                return;
            }

            InboxViewModel = new InboxViewModel();
            InboxViewModel.UnreadCountChanged += OnInboxUnreadCountChanged;
            InboxViewModel.OpenSourceRequested += OnInboxOpenSourceRequested;
            InboxViewModel.LoadAsync().FireAndForget();
        }

        /// <summary>
        /// Builds the Models section on first navigation.
        ///
        /// Deferred rather than built at startup because the constructor reads the model
        /// config and scans the model root recursively, which on a drive holding tens of
        /// gigabytes of GGUF files is real work to do for a section the user may never open.
        /// </summary>
        private void InitializeModelStudio()
        {
            if (ModelStudioViewModel != null)
            {
                return;
            }

            AutomatonDebug.LogInfo("MainWindowViewModel.InitializeModelStudio: creating the Models section");

            // A null path means the default location; the settings service is handed over
            // so the section can remember a location the user picks.
            //
            // The application config goes with it so the Launch tab can move the Director's
            // endpoint when the voice model turns out to be the inference model - the same
            // weights are served once, not twice.
            ModelStudioViewModel = new ModelStudioViewModel(
                _settingsService?.LoadSettings().ModelConfigPath,
                _settingsService,
                _serviceProvider?.GetService<AppConfig>(),
                _serviceProvider?.GetService<IConfigService>());

            // The scan walks the whole model root, so it runs off the UI thread and the
            // section appears immediately showing "Scanning...".
            ModelStudioViewModel.Launch.LoadModelsAsync().FireAndForget();

            // Same for the Images tab, which additionally shells out to sd-cli to ask
            // what the installed build supports.
            ModelStudioViewModel.Images.LoadAsync().FireAndForget();
        }


        /// <summary>Builds the Images page on first use.</summary>
        private void InitializeImages()
        {
            if (ImagesViewModel != null)
            {
                return;
            }

            var configService = _serviceProvider?.GetService<IConfigService>();
            if (configService == null)
            {
                AutomatonDebug.LogError("MainWindowViewModel.InitializeImages: no IConfigService; the Images page cannot be built");
                return;
            }

            AutomatonDebug.LogInfo("MainWindowViewModel.InitializeImages: creating the Images page");
            ImagesViewModel = new ImagesViewModel(configService);
        }

        /// <summary>Builds the Music page on first use.</summary>
        private void InitializeMusic()
        {
            if (MusicViewModel != null)
            {
                return;
            }

            var configService = _serviceProvider?.GetService<IConfigService>();
            if (configService == null)
            {
                AutomatonDebug.LogError("MainWindowViewModel.InitializeMusic: no IConfigService; the Music page cannot be built");
                return;
            }

            AutomatonDebug.LogInfo("MainWindowViewModel.InitializeMusic: creating the Music page");
            MusicViewModel = new MusicViewModel(configService);
        }

        /// <summary>
        /// Starts the ACE-Step server at launch when the Music page's Auto start is ticked. The
        /// flag is read from the config first, so a launch that starts nothing builds nothing.
        /// </summary>
        public async Task AutoStartMusicServerAsync()
        {
            AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartMusicServerAsync: Entry");
            try
            {
                var configService = _serviceProvider?.GetService<IConfigService>();
                if (configService?.LoadOrCreateConfig().Music?.AutoStart != true)
                {
                    AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartMusicServerAsync: Exit - auto start is off");
                    return;
                }

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    InitializeMusic();
                    if (MusicViewModel == null)
                    {
                        AutomatonDebug.LogWarning("MainWindowViewModel.AutoStartMusicServerAsync: the Music page did not build; nothing started");
                        return;
                    }

                    await MusicViewModel.AutoStartAsync();
                });

                AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartMusicServerAsync: Exit");
            }
            catch (Exception ex)
            {
                // A convenience: never let it stop the application from finishing its startup.
                AutomatonDebug.LogError($"MainWindowViewModel.AutoStartMusicServerAsync: Exit - {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Starts the model servers ticked for autostart in Model Studio.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The flags are read straight from the Model Studio config file first, which is a
        /// small JSON read, and this returns immediately when nothing is ticked. That check
        /// exists because the alternative - building the Models section to ask it - scans the
        /// whole model root, and a startup that has been asked to autostart nothing must not
        /// pay for a recursive walk of a drive holding tens of gigabytes of GGUF files.
        /// </para>
        /// <para>
        /// Everything here runs on the UI thread because it touches the section's observable
        /// collections, but it is awaited by nobody: the window is already up, and a model
        /// server takes long enough to load that blocking on it would be visible.
        /// </para>
        /// </remarks>
        public async Task AutoStartModelServersAsync()
        {
            AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartModelServersAsync: Entry");

            try
            {
                var configPath = _settingsService?.LoadSettings().ModelConfigPath;
                var config = new ModelStudioConfigService(configPath).Load();

                if (!config.AutoStartInference && !config.AutoStartVoice && !config.AutoStartEmbedding)
                {
                    AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartModelServersAsync: Exit - nothing is set to autostart");
                    return;
                }

                AutomatonDebug.LogInfo($"MainWindowViewModel.AutoStartModelServersAsync: inference={config.AutoStartInference}, voice={config.AutoStartVoice}, embedding={config.AutoStartEmbedding}; opening the Models section");

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    InitializeModelStudio();

                    var launch = ModelStudioViewModel?.Launch;
                    if (launch == null)
                    {
                        AutomatonDebug.LogWarning("MainWindowViewModel.AutoStartModelServersAsync: the Models section did not build; nothing started");
                        return;
                    }

                    await launch.AutoStartAsync();
                });

                AutomatonDebug.LogInfo("MainWindowViewModel.AutoStartModelServersAsync: Exit");
            }
            catch (Exception ex)
            {
                // Autostart is a convenience. A failure here must never stop the application
                // from finishing its startup.
                AutomatonDebug.LogError($"MainWindowViewModel.AutoStartModelServersAsync: Exit - {ex.GetType().Name}: {ex.Message}");
            }
        }
        private void OnInboxUnreadCountChanged(int count)
        {
            Dispatcher.UIThread.Post(() =>
                _inboxMenuItem.Label = count > 0 ? $"Inbox ({count})" : "Inbox");
        }

        /// <summary>
        /// Opens the conversation behind a calendar task, run or inbox alert. A thread in the
        /// project tree is selected normally; the workspace chat goes to Welcome; anything else
        /// (a legacy task/watch child session) opens in the read-only worker viewer.
        /// </summary>
        private void OnInboxOpenSourceRequested(string stateId)
        {
            if (string.IsNullOrWhiteSpace(stateId))
            {
                return;
            }

            Dispatcher.UIThread.Post(() => OpenConversationByStateIdAsync(stateId).FireAndForget());
        }

        private async Task OpenConversationByStateIdAsync(string stateId)
        {
            AutomatonDebug.Log($"MainWindowViewModel.OpenConversationByStateIdAsync: Entry - stateId={stateId}");
            var item = EnumerateMenuItems(MenuItems).FirstOrDefault(i =>
                i.ViewType == "ProjectThread" &&
                i.Thread != null &&
                string.Equals(i.Thread.StateFilePath, stateId, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                SelectMenuItem(item, suppressNavigation: true);
                await HandleSelectedMenuItemChangedAsync(item);
                AutomatonDebug.Log($"MainWindowViewModel.OpenConversationByStateIdAsync: Exit - opened tree thread {item.Label}");
                return;
            }

            if (string.Equals(stateId, "desktop_default", StringComparison.OrdinalIgnoreCase))
            {
                // The Workspace chat has no entry in the tree, and the Welcome page holds no chat
                // (it clears the session), so it is shown the way a Director worker is: through a
                // transient ProjectThread selection, which puts the chat view on screen.
                var workspaceView = new MenuItemModel("Workspace Chat", UiIcons.Chat, "ProjectThread");
                SelectMenuItem(workspaceView, suppressNavigation: true);
                await SwitchToWorkspaceChatAsync();
                AutomatonDebug.Log($"MainWindowViewModel.OpenConversationByStateIdAsync: Exit - opened workspace chat, {_currentChatSession?.Messages.Count ?? 0} message(s)");
                return;
            }

            await OpenWorkerConversationAsync(stateId);
            AutomatonDebug.Log($"MainWindowViewModel.OpenConversationByStateIdAsync: Exit - opened {stateId} read-only");
        }

        private async Task OpenWorkerConversationAsync(string stateId)
        {
            if (string.IsNullOrWhiteSpace(stateId))
            {
                return;
            }

            var persistence = new ConversationPersistenceService(stateId);
            var state = await persistence.LoadStateAsync().ConfigureAwait(true);
            if (state == null)
            {
                StatusText = $"Worker conversation not found: {stateId}";
                return;
            }

            await SaveSessionBeforeSwitchAsync(_currentChatSession).ConfigureAwait(true);

            var workingDirectory = string.IsNullOrWhiteSpace(state.Directory)
                ? _workingDirectory
                : state.Directory;
            var displayName = string.IsNullOrWhiteSpace(state.DisplayName)
                ? "Director worker"
                : state.DisplayName;
            var session = GetOrCreateSession(
                $"director-worker-view:{stateId}",
                workingDirectory,
                stateId,
                threadId: stateId);

            session.IsReadOnly = true;
            session.IsLoaded = false;
            session.ShowThinkingEnabled = true;
            session.ShowToolCallsEnabled = true;

            // A transient ProjectThread selection reuses the full chat transcript view without
            // adding an operational worker session to the user's project/thread tree.
            var workerView = new MenuItemModel(displayName, UiIcons.Chat, "ProjectThread");
            SelectMenuItem(workerView, suppressNavigation: true);
            SetCurrentSession(session);

            var loaded = await LoadConversationTranscriptAsync(
                session,
                displayName,
                forceRefresh: true,
                suppressLoadingDialog: true).ConfigureAwait(true);

            IsProjectThreadActive = true;
            ActiveProjectName = "Director worker";
            ActiveThreadName = displayName;
            ActiveConversationPath = workingDirectory;
            StatusText = loaded
                ? "Worker conversation (read only)"
                : "Could not load worker conversation";
        }

        private void TogglePane()
        {
            if (IsPaneOpen && SidebarWidth > 0)
            {
                _lastExpandedSidebarWidth = SidebarWidth;
                SidebarWidth = 0;
                IsPaneOpen = false;
                return;
            }

            SidebarWidth = Math.Max(_lastExpandedSidebarWidth, 220);
            IsPaneOpen = true;
        }

}
