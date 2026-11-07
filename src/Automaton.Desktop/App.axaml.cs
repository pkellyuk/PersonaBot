using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using System.Linq;
using Avalonia.Markup.Xaml;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;
using Automaton.Core.Services.Search;
using Automaton.Core.Services.WebUi;
using Automaton.Tools.DependencyInjection;
using Automaton.Tools.Services;
using Automaton.UI;
using Automaton.UI.Services;
using Automaton.UI.Surfaces;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using Automaton.Tools.Tools;
using Automaton.Desktop.Services;
using Automaton.UI.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Avalonia.Styling;

namespace Automaton.Desktop;

public partial class App : Application
{
    private IServiceProvider? _serviceProvider;

    /// <summary>Remote Director hosts, kept alive for the process lifetime. See StartRemoteDirectorHosts.</summary>
    private static readonly List<Automaton.UI.Services.RemoteDirectorHost> _remoteDirectorHosts = new();

    // Answers a Director client's "send me your chats" (XADVPS.md §2); held for the app's life.
    private static Automaton.Core.Services.DirectorChatTreeHost? _chatTreeHost;

    // A Director client's view of this device's Inbox (XADVPS.md §0f); held for the app's life.
    private static Automaton.Core.Services.DirectorInboxHost? _inboxHost;

    /// <summary>Cached "can this machine serve a Director" probe, shared by both hosts.</summary>
    private static Automaton.UI.Services.DirectorServiceability? _serviceability;
    private static List<Avalonia.Styling.Style>? _activeFontStyles;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DisableAvaloniaDataAnnotationValidation();
            
            _serviceProvider = ConfigureServices();
            ApplyConfiguredTheme(_serviceProvider.GetRequiredService<AppConfig>());
            StartConnectionServices(_serviceProvider);
            StartSearchIndexer();
            _serviceProvider.GetRequiredService<CalendarSchedulerService>().Start();

            // A goal stored as Running is a lie at startup - nothing is executing yet.
            // Requeue those before anything can read the roster.
            _ = _serviceProvider.GetRequiredService<DirectorGoalService>().ReconcileInterruptedAsync();

            var mainViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();

            var mainWindow = new MainWindow
            {
                DataContext = mainViewModel,
            };
            
            // Set up settings service and restore window state
            var settingsService = _serviceProvider.GetRequiredService<Automaton.UI.Services.SettingsService>();
            var settings = settingsService.LoadSettings();
            
            // Initialize syslog with saved settings
            AutomatonDebug.Initialize(new SyslogConfig
            {
                SyslogEnabled = settings.SyslogEnabled,
                SyslogServerIp = settings.SyslogServerIp ?? string.Empty,
                SyslogServerPort = settings.SyslogServerPort,
                SyslogMinimumSeverity = settings.SyslogMinimumSeverity,
                SyslogAsyncLogging = settings.SyslogAsyncLogging,
                SyslogIncludeTimestamp = settings.SyslogIncludeTimestamp,
                SyslogIncludeSeverity = settings.SyslogIncludeSeverity,
                SyslogIncludeHostname = settings.SyslogIncludeHostname,
                SyslogIncludeThreadId = settings.SyslogIncludeThreadId
            });
            Console.WriteLine("[App] Syslog initialized from saved settings");
            
            mainWindow.SetSettingsService(settingsService);
            mainWindow.RestoreWindowState(settings);
            Console.WriteLine($"[App] Restored window state: {settings.WindowWidth}x{settings.WindowHeight}");
            
            // Apply saved font settings
            ApplyFontSettings(settings);
            
            desktop.MainWindow = mainWindow;

            // Whatever Model Studio has been ticked to autostart. Deliberately not awaited:
            // it opens the Models section, which scans the model root, and then waits on a
            // model server that can take a minute to load. The window is up by now and must
            // not wait for either. It returns immediately when nothing is ticked.
            _ = mainViewModel.AutoStartModelServersAsync();

            // The ACE-Step music server, when the Music page's Auto start is ticked (MUSIC.md §6).
            // Not awaited either; returns at once when it is off.
            _ = mainViewModel.AutoStartMusicServerAsync();

            // The face server, when the Faces tab's Auto start is ticked (FACEUI.md). The camera
            // stays off; only the models load. Off the UI thread, and returns at once when off.
            var faceConfigService = _serviceProvider.GetService<IConfigService>();
            _ = Task.Run(() => AutoStartFaceServer(faceConfigService));

            // The computer-use viewer opens itself the moment the model takes control,
            // so the operator sees what is happening on their machine without having to
            // know a window exists. Resolved lazily so it always owns the live main
            // window rather than a captured one.
            Automaton.UI.Views.ComputerUseViewerWindow.AutoOpenOnSessionStart(
                () => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow);

            // A drawn pointer that glides to wherever the model aims, so its zooms and
            // clicks are visible on the desktop itself rather than only in the viewer.
            Automaton.UI.Views.ComputerUseGhostCursorWindow.Attach();

            // Ctrl+Alt+Shift+V shows or hides the viewer from anywhere — while the model
            // drives another app, that app has the keyboard, not Automaton.
            Automaton.UI.Views.ComputerUseViewerHotkey.Register(() =>
                Automaton.UI.Views.ComputerUseViewerWindow.Toggle(
                    () => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow));

            // The viewer and the ghost are unowned windows, and the app exits when its last
            // window closes — hidden ones included. Without closing them here, closing the
            // main window after any computer-use session left Automaton running.
            mainWindow.Closed += (_, _) =>
            {
                Automaton.UI.Views.ComputerUseViewerHotkey.Unregister();
                Automaton.UI.Views.ComputerUseViewerWindow.CloseIfOpen();
                Automaton.UI.Views.VpsScreenWindow.CloseIfOpen();
                Automaton.UI.Views.ComputerUseGhostCursorWindow.CloseIfOpen();
            };

            desktop.Exit += (_, _) =>
            {
                try
                {
                    // Stop MCP child processes so no orphaned servers outlive the app.
                    _serviceProvider?.GetService<Automaton.Mcp.Integration.McpConnectionManager>()
                        ?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[App] Error stopping MCP servers on exit: {ex.Message}");
                }

                StopSpawnedModelServers();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Stops the llama-server and whisper-server processes Automaton started itself —
    /// the main model server, Whisper, and the Director model — so none of them outlive
    /// the app holding a port and its VRAM.
    ///
    /// Deliberately scoped to the processes <see cref="Automaton.Core.ModelStudio.LlamaServerLauncher"/>
    /// launched, never a sweep over every process of that name: a server the user started
    /// themselves outside Automaton must survive Automaton closing. The launchers already
    /// enforce that scoping; this only completes the chain by disposing their owner, which
    /// nothing did before, so every spawned server was orphaned on exit.
    ///
    /// The Models section is built lazily on first navigation, so a session that never
    /// opened it has nothing to stop and this is a no-op.
    /// </summary>
    /// <summary>Starts the face server at launch when its Auto start is ticked.</summary>
    private static void AutoStartFaceServer(IConfigService? configService)
    {
        try
        {
            var config = configService?.LoadOrCreateConfig().FaceDetect;
            if (config?.AutoStart != true)
            {
                AutomatonDebug.Log("App.AutoStartFaceServer: auto start is off");
                return;
            }

            var result = new Automaton.Core.Faces.FaceServerLauncher().Start(config, "desktop", tieToThisProcess: true);
            AutomatonDebug.Log($"App.AutoStartFaceServer: {result.Outcome} - {result.Message}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"App.AutoStartFaceServer: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void StopSpawnedModelServers()
    {
        AutomatonDebug.Log("App.StopSpawnedModelServers: Entry");

        try
        {
            var mainViewModel = _serviceProvider?.GetService<MainWindowViewModel>();
            if (mainViewModel == null)
            {
                AutomatonDebug.Log("App.StopSpawnedModelServers: Exiting - no MainWindowViewModel");
                return;
            }

            // The Music page owns the ACE-Step server; disposing it stops the server and any song.
            var music = mainViewModel.MusicViewModel;
            if (music != null)
            {
                AutomatonDebug.Log("App.StopSpawnedModelServers: Disposing the Music page to stop its music server");
                music.Dispose();
            }
            else
            {
                // A chat's music_control can start the server without the Music page ever being
                // opened; it is found through its state file.
                var stopped = new Automaton.Core.Music.MusicServerLauncher().Stop();
                AutomatonDebug.Log($"App.StopSpawnedModelServers: music server started by a chat stopped={stopped}");
            }

            // Live voice's speech-to-text server, found through its state file (LIVEVOICE.md §5).
            var sttStopped = new Automaton.Core.Voice.SpeechToTextServer().Stop();
            AutomatonDebug.Log($"App.StopSpawnedModelServers: speech-to-text server stopped={sttStopped}");
            var ttsStopped = new Automaton.Core.Voice.TextToSpeechServer().Stop();
            AutomatonDebug.Log($"App.StopSpawnedModelServers: text-to-speech server stopped={ttsStopped}");

            // The face server (FACEUI.md), found through its state file whoever started it.
            var facesStopped = new Automaton.Core.Faces.FaceServerLauncher().Stop();
            AutomatonDebug.Log($"App.StopSpawnedModelServers: face server stopped={facesStopped}");

            var modelStudio = mainViewModel.ModelStudioViewModel;
            if (modelStudio == null)
            {
                AutomatonDebug.Log("App.StopSpawnedModelServers: Exiting - Models section was never opened, so nothing was spawned");
                return;
            }

            AutomatonDebug.Log("App.StopSpawnedModelServers: Disposing the Models section to stop its launched servers");
            modelStudio.Dispose();
            AutomatonDebug.Log("App.StopSpawnedModelServers: Exiting - spawned model servers stopped");
        }
        catch (Exception ex)
        {
            // Shutdown must continue regardless; a failure here is worth recording but
            // must never block the app from closing.
            AutomatonDebug.LogError($"App.StopSpawnedModelServers: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"[App] Error stopping spawned model servers on exit: {ex.Message}");
        }
    }

    private void ApplyConfiguredTheme(AppConfig appConfig)
    {
        RequestedThemeVariant = ThemeColors.FromName(appConfig.Theme);
    }

    private void ApplyFontSettings(Automaton.UI.Services.AppSettings settings)
    {
        var fontFamily = string.IsNullOrEmpty(settings.FontFamily) || settings.FontFamily == "Default (Segoe UI)"
            ? "Segoe UI"
            : settings.FontFamily;
        var fontSize = settings.FontSize > 0 ? settings.FontSize : 12;
        ApplyFontSettings(fontFamily, fontSize);
    }

    /// <summary>
    /// Static method to apply font settings at runtime (called from SettingsViewModel).
    /// </summary>
    public static void ApplyFontSettings(string fontFamily, double fontSize)
    {
        try
        {
            var actualFamily = string.IsNullOrEmpty(fontFamily) || fontFamily == "Default (Segoe UI)"
                ? "Segoe UI"
                : fontFamily;

            if (Application.Current is not App app) return;

            // Get the main window if available. At startup the window may not yet
            // be assigned to desktop.MainWindow, so we fall back to app.Styles.
            var window = (app.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            
            if (window != null)
            {
                // Remove previously inserted font styles from the main window.
                if (_activeFontStyles != null)
                {
                    foreach (var style in _activeFontStyles)
                    {
                        window.Styles.Remove(style);
                    }
                    _activeFontStyles = null;
                }
            }
            else
            {
                // Fallback: remove from app.Styles (used at startup before the window is assigned).
                if (_activeFontStyles != null)
                {
                    foreach (var style in _activeFontStyles)
                    {
                        app.Styles.Remove(style);
                    }
                    _activeFontStyles = null;
                }
            }

            var newStyles = new List<Avalonia.Styling.Style>(6);

            // Apply font styles to specific control types
            void AddStyle(Type controlType)
            {
                var style = new Avalonia.Styling.Style(x => x.OfType(controlType));
                style.Setters.Add(new Avalonia.Styling.Setter(
                    Avalonia.Controls.TextBlock.FontFamilyProperty,
                    new Avalonia.Media.FontFamily(actualFamily)));
                if (fontSize > 0)
                {
                    style.Setters.Add(new Avalonia.Styling.Setter(
                        Avalonia.Controls.TextBlock.FontSizeProperty, fontSize));
                }
                newStyles.Add(style);
            }

            AddStyle(typeof(Avalonia.Controls.TextBlock));
            AddStyle(typeof(Avalonia.Controls.SelectableTextBlock));
            AddStyle(typeof(Avalonia.Controls.TextBox));
            AddStyle(typeof(Avalonia.Controls.ComboBox));
            AddStyle(typeof(Avalonia.Controls.Button));
            AddStyle(typeof(Avalonia.Controls.CheckBox));

            // Insert at index 0 so explicit per-element values still win.
            for (int i = newStyles.Count - 1; i >= 0; i--)
            {
                if (window != null)
                    window.Styles.Insert(0, newStyles[i]);
                else
                    app.Styles.Insert(0, newStyles[i]);
            }

            _activeFontStyles = newStyles;

            Console.WriteLine($"[App] Applied font at runtime: Family={actualFamily}, Size={fontSize}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[App] Failed to apply font at runtime: {ex.Message}");
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        
        services.AddLogging(builder => builder.AddConsole());
        
        // Load configuration using shared ConfigService
        var configService = new ConfigService();
        var appConfig = configService.LoadOrCreateConfig();
        
        // Sync LlmConfig model with the selected provider's default model
        var providerId = string.IsNullOrWhiteSpace(appConfig.Llm.Provider)
            ? appConfig.DefaultProvider
            : appConfig.Llm.Provider;
        
        if (appConfig.Providers.TryGetValue(providerId, out var providerConfig))
        {
            if (!string.IsNullOrEmpty(providerConfig.DefaultModel))
            {
                appConfig.Llm.Model = providerConfig.DefaultModel;
            }

            if (providerConfig.MaxContextTokens.HasValue && providerConfig.MaxContextTokens.Value > 0)
            {
                appConfig.Llm.ContextLimitTokens = providerConfig.MaxContextTokens.Value;
            }

            appConfig.Llm.Provider = providerId;
        }
        
        services.AddSingleton<IConfigService>(configService);
        services.AddSingleton(appConfig);
        services.AddSingleton(appConfig.Llm);
        services.AddSingleton(new ConversationCompressionSettings
        {
            ContextLimitTokens = appConfig.Llm.ContextLimitTokens,
            RecentMessagesToKeep = appConfig.Llm.RecentMessagesToKeep,
            SummaryMaxCharacters = appConfig.Llm.SummaryMaxCharacters
        });
        
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<Automaton.Mcp.Integration.McpConnectionManager>();
        services.AddSingleton<BackgroundProcessManager>();
        services.AddSingleton<CalendarService>();
        services.AddSingleton<InboxService>();
#if WINDOWS
        services.AddSingleton<IRuntimeWebViewService, DesktopRuntimeWebViewService>();
#else
        services.AddSingleton<IRuntimeWebViewService, LinuxWebViewService>();
#endif
        services.AddSingleton<ChatSurfaceEventBus>();
        services.AddSingleton<ChatSurfaceProducer>();
        services.AddSingleton<ILiveWebChatController, LiveWebChatController>();
        services.AddSingleton<Automaton.UI.Surfaces.IEmbeddedWebChatHostFactory, Automaton.Desktop.Controls.EmbeddedWebChatHostFactory>();
        
        // Tools
        services.AddSingleton<ITool, ReadTool>();
        services.AddSingleton<ITool, GlobTool>();
        services.AddSingleton<ITool, EditTool>();
        services.AddSingleton<ITool, AnchorEditTool>();
        services.AddSingleton<ITool, FuzzyEditTool>();
        services.AddSingleton<ITool, ApplyUnifiedDiffTool>();
        services.AddSingleton<ITool, CSharpAstEditTool>();
        services.AddSingleton<ITool, CSharpScriptTool>();
        services.AddSingleton<ITool, ShellTool>();
        services.AddSingleton<ITool, ProcessStatusTool>();
        services.AddSingleton<ITool, ProcessWaitTool>();
        services.AddSingleton<ITool, ProcessCancelTool>();
        services.AddSingleton<ITool, SshExecTool>();
        services.AddSingleton<ITool, WebFetchTool>();
        services.AddSingleton<ITool, WebViewOpenTool>();
        services.AddSingleton<ITool, WebViewNavigateTool>();
        services.AddSingleton<ITool, WebViewEvalTool>();
        services.AddSingleton<ITool, WebViewSnapshotTool>();
        services.AddSingleton<ITool, WebViewStatusTool>();
        services.AddSingleton<ITool, WebViewDomQueryTool>();
        services.AddSingleton<ITool, WebViewClickTool>();
        services.AddSingleton<ITool, WebViewTypeTool>();
        services.AddSingleton<ITool, WebViewScrollTool>();
        services.AddSingleton<ITool, WebViewSubmitTool>();
        services.AddSingleton<ITool, WebViewWaitForTool>();
        services.AddSingleton<ITool, WebViewCloseTool>();
        services.AddSingleton<ITool, WriteTool>();
        services.AddSingleton<ITool, GetSecondOpinionTool>();
        services.AddSingleton<ITool, GenerateMusicTool>();
        services.AddSingleton<ITool, MusicControlTool>();
        services.AddSingleton<ITool, GenerateImageTool>();
        services.AddSingleton<ITool, ImageControlTool>();
        services.AddSingleton<ITool, FaceDetectTool>();
        services.AddSingleton<ITool, CameraLookTool>();
        services.AddSingleton<ITool, TaskListTool>();
        // Background workers (cloud-model chats only). The conversation service is resolved when a worker
        // starts, not here: it needs the tools, so taking it now would be a circular dependency.
        services.AddSingleton(provider => new Automaton.Core.Services.Workers.BackgroundWorkerService(
            () => provider.GetService<Automaton.Core.Services.IRemoteConversationService>()));
        services.AddSingleton<ITool, BackgroundWorkerTool>();
        // Automaton control tools require IAutomatonControlService (CLI-specific feature)
        // services.AddSingleton<ITool, StartAutomatonTool>();
        // services.AddSingleton<ITool, StopAutomatonTool>();
        services.AddSingleton<ITool, SetGoalsTool>();
        services.AddSingleton<ITool, GetGoalsTool>();
        services.AddSingleton<ITool, UpdateGoalsTool>();
        services.AddSingleton<ITool, DeleteGoalsTool>();
        services.AddGoalTrackingTools();
        services.AddSingleton<ITool, CalendarControlTool>();
        services.AddSingleton<ITool, QuestionTool>();
        // Conversation search tools
        services.AddSingleton<ITool, RememberTool>();
        services.AddSingleton<ITool, RememberGlobalTool>();
        services.AddSingleton<ITool, GetConversationTool>();
        services.AddSingleton<ITool, ConversationSummariesTool>();
        services.AddSingleton<ITool, ManageChatsTool>();
        services.AddSingleton<ITool, RebuildSearchIndexTool>();
        // Dream curation tools — only useful inside a chat with the Dream toggle on.
        services.AddSingleton<ITool, DreamWriteTool>();
        services.AddSingleton<ITool, DreamReadTool>();
        services.AddSingleton<ITool, DreamListTool>();
        // Desktop computer use: grid-labelled screenshots plus mouse and keyboard
        // injection. Registered here rather than in the shared toolset because these
        // drive the operator's real machine and the desktop is the head that can
        // actually ask them for permission first. Windows-only; the registrar refuses
        // and logs on anything else. See XCU.md.
        services.AddComputerUseTools();

        // UI-specific tools
        services.AddSingleton<ITool, SyslogShellTool>();
        // (SyslogTool.cs is the older version, SyslogShellTool.cs is the current implementation)
        // services.AddSingleton<ITool, SyslogTool>();
        // UI tools require IRuntimeUiService (CLI terminal UI feature)
        // services.AddSingleton<ITool, UiTreeGetTool>();
        // services.AddSingleton<ITool, UiWidgetCreateTool>();
        // services.AddSingleton<ITool, UiWidgetUpdateTool>();
        // services.AddSingleton<ITool, UiWidgetRemoveTool>();
        
        // AI Provider
        services.AddSingleton<IProviderFactory, Automaton.AI.Services.ProviderFactory>();
        services.AddSingleton<IAIProvider>(provider =>
        {
            var providerFactory = provider.GetRequiredService<IProviderFactory>();
            var config = provider.GetRequiredService<AppConfig>();
            var llm = provider.GetRequiredService<LlmConfig>();
            
            var providerId = string.IsNullOrWhiteSpace(llm.Provider)
                ? config.DefaultProvider
                : llm.Provider;
            
            if (!config.Providers.TryGetValue(providerId, out var providerConfig))
            {
                throw new InvalidOperationException($"Provider '{providerId}' was not found in .automaton/config.json.");
            }
            
            return providerFactory.CreateProvider(providerId, providerConfig);
        });
        services.AddSingleton<ConversationTurnProcessor>();
        
        services.AddSingleton<Automaton.UI.Services.SettingsService>();
        services.AddSingleton<DeviceIdentityService>();
        services.AddSingleton<ConnectionConfigService>();
        services.AddSingleton<ConnectionRuntimeStatusService>();
        services.AddSingleton<DeviceTopologyService>();
        services.AddSingleton<IRemoteConversationService>(provider =>
        {
            try
            {
                return ActivatorUtilities.CreateInstance<RemoteConversationService>(provider);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RemoteConversationService] Disabled: {ex.Message}");
                return null!;
            }
        });
        services.AddSingleton<CalendarSchedulerService>(provider =>
            new CalendarSchedulerService(
                provider.GetRequiredService<CalendarService>(),
                provider.GetService<IRemoteConversationService>(),
                provider.GetRequiredService<InboxService>()));
        services.AddSingleton<DirectorGoalService>();
        services.AddSingleton<Automaton.AI.Director.DirectorConversationService>(provider =>
            new Automaton.AI.Director.DirectorConversationService(
                provider.GetRequiredService<DirectorGoalService>(),
                provider.GetRequiredService<VoiceDirectorService>(),
                provider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>(),
                provider.GetRequiredService<AppConfig>(),
                provider.GetRequiredService<IConfigService>(),
                provider.GetRequiredService<ConversationCompressionSettings>(),
                provider.GetRequiredService<IToolRegistry>(),
                calendarService: provider.GetService<CalendarService>()));
        services.AddSingleton<VoiceDirectorService>(provider =>
        {
            var director = new VoiceDirectorService(
                provider.GetRequiredService<DirectorGoalService>(),
                provider.GetService<IRemoteConversationService>());

            // The saved Max workers, read fresh: the AppConfig singleton is a startup copy.
            var saved = provider.GetRequiredService<IConfigService>().LoadOrCreateConfig().Director?.MaxWorkers
                ?? new DirectorConfig().MaxWorkers;
            director.MaxConcurrentWorkers = DirectorConfig.ClampWorkers(saved);
            AutomatonDebug.Log($"App.ConfigureServices: Director runs up to {director.MaxConcurrentWorkers} worker(s)");
            return director;
        });
        services.AddSingleton<IRemoteCommandHandler>(provider =>
            new DefaultRemoteCommandHandler(
                provider.GetRequiredService<DeviceIdentityService>(),
                provider.GetRequiredService<DeviceTopologyService>(),
                provider.GetRequiredService<IAutomatonControlService>(),
                provider.GetService<IRemoteConversationService>(),
                Environment.CurrentDirectory));
        // Register AutomatonControlService for autonomous mode support
        services.AddSingleton<IAutomatonControlService, AutomatonLoopService>();
        services.AddSingleton<IDreamControlService, DreamLoopService>();
        services.AddSingleton<RemoteSessionService>(provider =>
            new RemoteSessionService(
                provider.GetRequiredService<DeviceIdentityService>(),
                provider.GetRequiredService<IRemoteCommandHandler>(),
                provider.GetService<IRemoteConversationService>(),
                provider.GetRequiredService<DeviceTopologyService>(),
                provider.GetRequiredService<InboxService>()));
        services.AddSingleton<ScreenViewService>();
        services.AddSingleton<SlaveConnectionService>();
        services.AddSingleton<CertificateService>();
        services.AddSingleton<IMasterCertificateService, DesktopMasterCertificateService>();
        services.AddSingleton<MasterServerService>();
        // Sending a project to another machine. Both transports are built because a
        // device is master or slave depending on how it is configured, and an arriving
        // transfer must be handled on whichever socket it came down; the hub picks
        // between them when this device is the one sending.
        services.AddSingleton<FileTransferHub>(provider => new FileTransferHub(
            new MasterFileTransferTransport(
                provider.GetRequiredService<MasterServerService>(),
                provider.GetRequiredService<DeviceIdentityService>()),
            new SlaveFileTransferTransport(
                provider.GetRequiredService<SlaveConnectionService>(),
                provider.GetRequiredService<DeviceIdentityService>()),
            () => provider.GetRequiredService<ConnectionConfigService>().LoadOrCreate().Mode));

        services.AddSingleton<WebUiSessionService>(_ => new WebUiSessionService(ConfigDatabase.Instance));

        // Guest invites into one chat (GUESTS.md). The runner is resolved per turn: it is
        // built late, and can be absent when its construction failed.
        services.AddSingleton<Automaton.Core.Services.Guests.GuestInviteService>(_ =>
            new Automaton.Core.Services.Guests.GuestInviteService(ConfigDatabase.Instance));
        services.AddSingleton<Automaton.Core.Services.Guests.GuestChatService>(provider =>
            new Automaton.Core.Services.Guests.GuestChatService(
                provider.GetRequiredService<Automaton.Core.Services.Guests.GuestInviteService>(),
                () => provider.GetService<IRemoteConversationService>()));
        // Group chats (MULTICHAT.md). The runner is resolved per turn, as for guests; the work
        // chats start from the same system prompt template as an ordinary chat.
        services.AddSingleton<Automaton.Core.Services.GroupChat.GroupChatService>(provider =>
            new Automaton.Core.Services.GroupChat.GroupChatService(
                new Automaton.Core.Services.GroupChat.ConfigDatabaseGroupChatStore(ConfigDatabase.Instance),
                () => provider.GetService<IRemoteConversationService>(),
                () => provider.GetService<IConfigService>()?.LoadOrCreateConfig(),
                () => Automaton.UI.Services.SystemPromptTemplate.Resolve(
                    provider.GetService<Automaton.UI.Services.SettingsService>()?.LoadSystemPromptTemplate())));
        services.AddSingleton<Automaton.Desktop.Services.GroupChat.GroupMcpHost>(provider =>
            new Automaton.Desktop.Services.GroupChat.GroupMcpHost(
                provider.GetRequiredService<Automaton.Core.Services.GroupChat.GroupChatService>(),
                provider.GetRequiredService<IConfigService>()));
        services.AddSingleton<Automaton.Core.Services.GroupChat.IGroupMcpEndpoint>(provider =>
            provider.GetRequiredService<Automaton.Desktop.Services.GroupChat.GroupMcpHost>());
        services.AddSingleton<ScreenViewCoordinator>();
        services.AddSingleton<IScreenViewCoordinator>(sp => sp.GetRequiredService<ScreenViewCoordinator>());
        services.AddSingleton<IConnectionRuntimeCoordinator, DesktopConnectionRuntimeCoordinator>();
        // Desktop-only: spawning and killing host processes is what this head can do and
        // the Android head cannot. Resolved as optional elsewhere, so the UI that depends
        // on it simply stays hidden there. See XPSEP.md.
        services.AddSingleton<Automaton.Core.Interfaces.IHeadlessHostSupervisor, HeadlessHostSupervisor>();
        // Registered only here, alongside the supervisor. It is what lets another device
        // ask this one for a host, over the tool-invoke RPC the tree already has - which is
        // how a headless thread works inside a remote project. See XPSEP.md.
        services.AddSingleton<ITool, Automaton.Tools.Tools.HeadlessHostTool>();
        services.AddSingleton<Automaton.UI.Services.ScreenViewDisplayService>();

        services.AddSingleton<MainWindowViewModel>(provider => 
            new MainWindowViewModel(provider, provider.GetRequiredService<LlmConfig>()));

        var serviceProvider = services.BuildServiceProvider();
        
        // Set the service provider for RemoteSessionService to access IConfigService
        RemoteSessionService.SetServiceProvider(serviceProvider);
        
        return serviceProvider;
    }

    /// <summary>
    /// Hands the master everything the browser WebUI needs, and points the
    /// desktop pairing prompt at it.
    /// </summary>
    /// <remarks>
    /// Done here rather than through the container because the WebUI's view of
    /// the chat IS the main view-model, which is built after the master service.
    /// It must run before the connection config is applied, since the endpoints
    /// are mapped as Kestrel's pipeline is built inside StartAsync. Attaching
    /// does not by itself serve anything - the WebUI stays unmapped unless the
    /// master's WebUiEnabled setting is on.
    /// </remarks>
    private static void AttachWebUi(IServiceProvider serviceProvider)
    {
        var masterServer = serviceProvider.GetRequiredService<MasterServerService>();
        var sessions = serviceProvider.GetRequiredService<WebUiSessionService>();
        var viewModel = serviceProvider.GetRequiredService<MainWindowViewModel>();

        // The browser's calendar and search read the same services the desktop
        // views do. The search service is resolved per request, because the
        // shared instance is rebuilt once this process becomes search.db's writer.
        var features = new Automaton.Desktop.Services.WebUi.WebUiFeatures
        {
            Calendar = serviceProvider.GetService<CalendarService>(),
            Scheduler = serviceProvider.GetService<CalendarSchedulerService>(),
            Search = () => ConversationSearchService.Instance,
        };

        masterServer.AttachWebUi(sessions, viewModel, features);
        masterServer.AttachGuests(
            serviceProvider.GetRequiredService<Automaton.Core.Services.Guests.GuestInviteService>(),
            serviceProvider.GetRequiredService<Automaton.Core.Services.Guests.GuestChatService>());
        viewModel.AttachWebUiSessions(sessions);
        viewModel.StartWebUiMirror();
    }

    /// <summary>
    /// Makes this process the one writer of search.db.
    /// </summary>
    /// <remarks>
    /// The desktop is the master, so it indexes: it hears its own chats save, it is told when a
    /// host finishes a turn, and it reconciles the index against config.db on a timer for
    /// everything else. Hosts and the CLI only read. If another process already holds the
    /// indexer lock this one does not index and says so - it never writes without the lock.
    /// See SEARCH.md.
    /// </remarks>
    private static void StartSearchIndexer()
    {
        AutomatonDebug.Log("App.StartSearchIndexer: Entry");
        try
        {
            SearchDatabase.ConfigureWritable();
            var db = SearchDatabase.Instance;

            // Null when no embedding model is set in Model Studio, which is the ordinary case on
            // a fresh machine: the vector worker never starts and search stays lexical.
            var embeddings = SemanticSearchSetup.TryCreateClient();
            var indexer = SearchIndexer.StartInThisProcess(null, embeddings);
            var generation = indexer?.Vectors?.Generation ?? 0;
            ConversationSearchService.ConfigureSemanticSearch(embeddings);

            AutomatonDebug.Log($"App.StartSearchIndexer: Exit - indexing={indexer != null}, vectors={indexer?.Vectors != null}, db={db.DatabasePath}");
            WriteSearchIndexerStatus($"indexing={indexer != null} vectors={indexer?.Vectors != null} generation={generation} embeddings={embeddings != null} db={db.DatabasePath}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"App.StartSearchIndexer: Exit - failed: {ex.Message}");
            WriteSearchIndexerStatus($"indexing=false error={ex.Message}");
        }
    }

    /// <summary>
    /// Leaves a one-line note of how the last indexer start went, beside the databases. "Is this
    /// process indexing, and if not why not" is the first question when search looks stale, and
    /// a process that decided not to index should say so somewhere that outlives its log.
    /// </summary>
    private static void WriteSearchIndexerStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        try
        {
            var path = Path.Combine(AutomatonPaths.HomeDirectory, "search-indexer.status");
            File.WriteAllText(path, $"{DateTime.UtcNow:O} {status}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"App.WriteSearchIndexerStatus: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts the group chat's 127.0.0.1 MCP endpoint, unless it is turned off in Settings.
    /// Independent of master or slave mode: agents on this machine join this machine's groups.
    /// </summary>
    private static void StartGroupChatMcp(IServiceProvider serviceProvider)
    {
        AutomatonDebug.Log("App.StartGroupChatMcp: Entry");
        try
        {
            var host = serviceProvider.GetRequiredService<Automaton.Desktop.Services.GroupChat.GroupMcpHost>();
            _ = Task.Run(async () =>
            {
                try
                {
                    await host.RestartAsync().ConfigureAwait(false);
                    AutomatonDebug.Log($"App.StartGroupChatMcp: running={host.IsRunning}, url={host.Url}, error={host.Error ?? "none"}");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"App.StartGroupChatMcp: the MCP endpoint did not start - {ex.GetType().Name}: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"App.StartGroupChatMcp: Exit - could not build the MCP endpoint - {ex.GetType().Name}: {ex.Message}");
            return;
        }

        AutomatonDebug.Log("App.StartGroupChatMcp: Exit - starting in the background");
    }

    private static void StartConnectionServices(IServiceProvider serviceProvider)
    {
        // Before the connection starts, not after: the slave advertises the "director"
        // capability in its register_hello, and the host is what sets that flag. Start
        // them the other way round and the first registration goes out without it, so a
        // phone's picker does not list this machine until it happens to reconnect.
        var serviceability = StartRemoteDirectorHosts(serviceProvider);
        AttachWebUi(serviceProvider);
        StartGroupChatMcp(serviceProvider);
        var coordinator = serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>();

        if (serviceability == null)
        {
            _ = coordinator.ApplyCurrentConfigAsync();
            return;
        }

        // And wait for the first probe to answer. Registration happens once per
        // connection and the capability list is fixed at that moment, so connecting
        // while "can this machine serve a Director" is still unanswered advertises the
        // wrong answer for the life of the connection. One local ping is worth that.
        _ = serviceability.RefreshAsync().ContinueWith(
            _ => coordinator.ApplyCurrentConfigAsync(),
            TaskScheduler.Default);
    }

    /// <summary>
    /// Lets a remote client (the Android helper) drive this machine's Director.
    ///
    /// Two hosts, because a client reaches this device by a different route depending
    /// on how it is configured: over its own listener when this machine is the master,
    /// or back through the master's routing when it is a slave. The host above the
    /// transport is identical in both cases, and only the route the client actually
    /// takes ever delivers anything.
    ///
    /// Held in static fields for the process lifetime: nothing else references them,
    /// and a collected host is a phone that goes quiet for no visible reason.
    /// </summary>
    private static Automaton.UI.Services.DirectorServiceability? StartRemoteDirectorHosts(IServiceProvider serviceProvider)
    {
        AutomatonDebug.Log("App.StartRemoteDirectorHosts: Entry");

        if (serviceProvider == null)
        {
            AutomatonDebug.LogError("App.StartRemoteDirectorHosts: serviceProvider is null");
            return null;
        }

        if (_remoteDirectorHosts.Count > 0)
        {
            AutomatonDebug.Log("App.StartRemoteDirectorHosts: Exiting - already started");
            return _serviceability;
        }

        try
        {
            var director = serviceProvider.GetRequiredService<Automaton.AI.Director.DirectorConversationService>();
            var voiceDirector = serviceProvider.GetRequiredService<VoiceDirectorService>();
            var identity = serviceProvider.GetRequiredService<DeviceIdentityService>();

            // Resolved lazily, per utterance: the text-to-speech service is rebuilt
            // when Settings are saved, and the recogniser is whatever the arbiter
            // currently holds. Capturing either one here would pin a stale instance.
            //
            // Both fall back to building their own, because both are otherwise created
            // on first *local* use: a machine nobody has dictated into since launch has
            // no recogniser, and would tell a phone it cannot hear when it can. The
            // fallbacks are transcription- and rendering-only; neither opens the
            // microphone or the speakers.
            Automaton.UI.Services.IAudioTranscriber? fallbackTranscriber = null;
            Automaton.UI.Services.ISpeechRenderer? fallbackRenderer = null;

            Func<Automaton.UI.Services.ISpeechRenderer?> renderer = () =>
                serviceProvider.GetRequiredService<MainWindowViewModel>().SpeechRenderer
                ?? (fallbackRenderer ??= Automaton.UI.Services.TextToSpeechServiceFactory.Create(
                        Automaton.UI.Services.TextToSpeechServiceFactory.CurrentProvider)
                    as Automaton.UI.Services.ISpeechRenderer);

            Func<Automaton.UI.Services.IAudioTranscriber?> transcriber = () =>
                Automaton.UI.Services.MicrophoneArbiter.Instance.Transcriber
                ?? (fallbackTranscriber ??= Automaton.UI.Services.VoiceRecognitionServiceFactory.Create()
                    as Automaton.UI.Services.IAudioTranscriber);

            // Serving a Director needs an ear or a voice that actually answers, not
            // just the objects that represent them - a Whisper client with no
            // whisper-server behind it is not an ear. Probed for real, cached, and read
            // synchronously here because describing the topology cannot wait on a
            // network round trip.
            var serviceability = new Automaton.UI.Services.DirectorServiceability(transcriber, renderer);
            Func<bool> serviceable = () => serviceability.CanServe;

            var masterServer = serviceProvider.GetRequiredService<MasterServerService>();
            masterServer.DirectorServiceable = serviceable;
            // A phone's live voice runs on the desktop's live voice servers and settings, and takes
            // over from the desktop's own live voice (LIVEVOICE.md §10i).
            Func<Automaton.Core.Voice.LiveVoiceConfig?> liveVoiceConfig = () =>
                serviceProvider.GetService<IConfigService>()?.LoadOrCreateConfig().LiveVoice;
            void OnPhoneGoingLive() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                serviceProvider.GetService<MainWindowViewModel>()?.OnRemoteLiveVoiceStarting());

            // A phone's live voice talking to a chat (XADVPS.md §0f): each spoken turn goes the way a
            // phone's typed message does, so the desk sees it run.
            var remoteSession = serviceProvider.GetService<RemoteSessionService>();
            Func<string, string, Action<string>, System.Threading.CancellationToken, Task<bool>>? SendSpokenTurn = remoteSession == null
                ? null
                : async (chat, text, onText, ct) => (await remoteSession.SendSpokenTurnAsync(chat, text, onText, ct)).Success;

            var masterTransport = new MasterDirectorTransport(masterServer, identity);
            var masterHost = new Automaton.UI.Services.RemoteDirectorHost(
                masterTransport,
                director,
                voiceDirector,
                renderer,
                transcriber,
                liveVoiceConfig);
            masterHost.LiveVoiceStarting += OnPhoneGoingLive;
            masterHost.SendSpokenTurn = SendSpokenTurn;
            _remoteDirectorHosts.Add(masterHost);

            var slaveConnection = serviceProvider.GetRequiredService<SlaveConnectionService>();
            slaveConnection.DirectorServiceable = serviceable;
            var slaveTransport = new SlaveDirectorTransport(slaveConnection, identity);
            var slaveHost = new Automaton.UI.Services.RemoteDirectorHost(
                slaveTransport,
                director,
                voiceDirector,
                renderer,
                transcriber,
                liveVoiceConfig);
            slaveHost.LiveVoiceStarting += OnPhoneGoingLive;
            slaveHost.SendSpokenTurn = SendSpokenTurn;
            _remoteDirectorHosts.Add(slaveHost);

            // The phone's Inbox screen (XADVPS.md §0f), on the same two transports.
            var inbox = serviceProvider.GetService<Automaton.Core.Services.InboxService>();
            if (inbox != null)
            {
                _inboxHost = new Automaton.Core.Services.DirectorInboxHost(inbox);
                _inboxHost.AddTransport(masterTransport);
                _inboxHost.AddTransport(slaveTransport);
            }
            else
            {
                AutomatonDebug.LogWarning("App.StartRemoteDirectorHosts: no Inbox service; the phone's Inbox screen will stay empty");
            }

            // Chat mode's "send me your chats" (XADVPS.md §2), on the same two transports.
            var chatTrees = new Automaton.Core.Services.DirectorChatTreeHost();
            // A phone's New chat (§2.2) is made through the desk's own project tree, which the
            // sidebar shows and whose next save would delete a chat it did not hold.
            chatTrees.CreateChatInFolder = async (folder, name) =>
            {
                var projects = serviceProvider.GetService<MainWindowViewModel>()?.ProjectsViewModel
                    ?? throw new InvalidOperationException("The desk's project tree is not ready yet.");
                var (project, thread) = await projects.CreateChatInFolderAsync(folder, name);
                return new Automaton.Core.Models.DirectorChatCreatedBody
                {
                    Ok = true,
                    ProjectId = project.Id,
                    ProjectName = project.Name,
                    ThreadId = thread.Id,
                    Name = thread.Name
                };
            };
            chatTrees.AddTransport(masterTransport);
            chatTrees.AddTransport(slaveTransport);
            _chatTreeHost = chatTrees;

            // The VPS for a Director client (XADVPS.md) listens on the same two transports, and
            // answers whether or not the Director itself can serve.
            if (OperatingSystem.IsWindows())
            {
                var vpsViewer = serviceProvider.GetService<Automaton.Core.Services.ComputerUse.VirtualBox.VpsRemoteViewer>();
                if (vpsViewer != null)
                {
                    vpsViewer.AddTransport(masterTransport);
                    vpsViewer.AddTransport(slaveTransport);
                    AutomatonDebug.Log("App.StartRemoteDirectorHosts: the VPS is served to Director clients on both transports");
                }
            }

            _serviceability = serviceability;
            AutomatonDebug.Log($"App.StartRemoteDirectorHosts: Exiting - {_remoteDirectorHosts.Count} host(s) listening");
            return serviceability;
        }
        catch (Exception ex)
        {
            // A missing Director must not stop the app starting; the phone simply gets
            // told there is no Director here.
            AutomatonDebug.LogError($"App.StartRemoteDirectorHosts: failed: {ex.Message}");
            return null;
        }
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        // In Avalonia 12, validation plugins are handled differently.
        // DataAnnotationsValidationPlugin is no longer accessible via BindingPlugins.
        // The validation behavior has been updated in Avalonia 12.
    }

}
