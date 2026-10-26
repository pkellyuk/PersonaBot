using Automaton.Tools.DependencyInjection;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using System.Linq;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Services;
using Automaton.UI;
using Automaton.UI.Services;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using Automaton.Android.Services;
using Automaton.Tools.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Android;

public partial class App : Application
{
    private IServiceProvider? _serviceProvider;
    private static bool _exceptionHandlersRegistered;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            DisableAvaloniaDataAnnotationValidation();
            
            _serviceProvider = ConfigureServices();
            ApplyConfiguredTheme(_serviceProvider.GetRequiredService<AppConfig>());

            // Set the service provider for RemoteSessionService to access IConfigService
            RemoteSessionService.SetServiceProvider(_serviceProvider);
            
            // For mobile, wrap MainWindow content in a ContentControl
            // since mobile doesn't use Window
            var mainViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            RegisterInAppExceptionHandlers();
            
            // Load and apply saved font settings
            var settingsService = _serviceProvider.GetRequiredService<Automaton.UI.Services.SettingsService>();
            var settings = settingsService.LoadSettings();
            ApplyFontSettings(settings);
            Console.WriteLine($"[Android] Applied font settings: Family={settings.FontFamily}, Size={settings.FontSize}");
            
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
            Console.WriteLine($"[Android] Syslog initialized: enabled={settings.SyslogEnabled}, server={settings.SyslogServerIp}:{settings.SyslogServerPort}");
            
            singleViewPlatform.MainView = new MainView
            {
                DataContext = mainViewModel
            };

            StartConnectionServices(_serviceProvider);
            _serviceProvider.GetRequiredService<CalendarSchedulerService>().Start();
        }

        base.OnFrameworkInitializationCompleted();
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

            // Apply font styles to specific control types
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.TextBlock), actualFamily, fontSize);
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.SelectableTextBlock), actualFamily, fontSize);
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.TextBox), actualFamily, fontSize);
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.ComboBox), actualFamily, fontSize);
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.Button), actualFamily, fontSize);
            ApplyStyleToControlType(app, typeof(Avalonia.Controls.CheckBox), actualFamily, fontSize);

            Console.WriteLine($"[Android] Applied font at runtime: Family={actualFamily}, Size={fontSize}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Android] Failed to apply font at runtime: {ex.Message}");
        }
    }

    private static void ApplyStyleToControlType(App app, Type controlType, string fontFamily, double fontSize)
    {
        var style = new Avalonia.Styling.Style(x => x.OfType(controlType));

        // Get the FontFamily property for TextBlock (shared by all text controls)
        var fontFamilyProp = Avalonia.Controls.TextBlock.FontFamilyProperty;
        style.Setters.Add(new Avalonia.Styling.Setter(fontFamilyProp, new Avalonia.Media.FontFamily(fontFamily)));

        if (fontSize > 0)
        {
            var fontSizeProp = Avalonia.Controls.TextBlock.FontSizeProperty;
            style.Setters.Add(new Avalonia.Styling.Setter(fontSizeProp, fontSize));
        }

        app.Styles.Insert(0, style);
    }

    /// <summary>
    /// Gets the appropriate working directory for Android file storage.
    /// On Android, we must use the app's private data directory.
    /// </summary>
    private static string GetAndroidWorkingDirectory()
    {
        try
        {
            // Use the app's private files directory
            // This is the recommended location for app-specific files on Android
            var context = global::Android.App.Application.Context;
            var filesDir = context.FilesDir?.AbsolutePath;
            
            if (!string.IsNullOrEmpty(filesDir))
            {
                // Create the .automaton subdirectory
                var automatonDir = Path.Combine(filesDir, ".automaton");
                Directory.CreateDirectory(automatonDir);
                Console.WriteLine($"[Android] Using working directory: {automatonDir}");
                return automatonDir;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Android] Error getting files directory: {ex.Message}");
        }
        
        // Fallback to a subdirectory of the cache directory
        try
        {
            var context = global::Android.App.Application.Context;
            var cacheDir = context.CacheDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(cacheDir))
            {
                var automatonDir = Path.Combine(cacheDir, ".automaton");
                Directory.CreateDirectory(automatonDir);
                Console.WriteLine($"[Android] Using cache directory: {automatonDir}");
                return automatonDir;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Android] Error getting cache directory: {ex.Message}");
        }
        
        // Last resort fallback - use temp directory
        var tempDir = Path.Combine(Path.GetTempPath(), "automaton-android");
        Directory.CreateDirectory(tempDir);
        Console.WriteLine($"[Android] Using temp directory: {tempDir}");
        return tempDir;
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        
        services.AddLogging(builder => builder.AddDebug());
        
        // Get Android-appropriate working directory for file storage
        // On Android, we must use the app's private data directory
        var workingDirectory = GetAndroidWorkingDirectory();
        
        // Load configuration from the shared home config path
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
        services.AddSingleton<BackgroundProcessManager>();
        services.AddSingleton<CalendarService>();
        services.AddSingleton<InboxService>();
        services.AddSingleton<IRuntimeWebViewService, AndroidRuntimeWebViewService>();
        services.AddSingleton<IExternalStorageAccessService, AndroidExternalStorageAccessService>();
        
        // Tools
        // Phone-only: reading and driving this device's screen through the accessibility
        // tree. Registered here rather than in the shared tool registration because no other
        // head has an accessibility service to talk to.
        services.AddSingleton<ITool, Accessibility.UiTreeTool>();
        services.AddSingleton<ITool, Accessibility.UiTapTool>();
        services.AddSingleton<ITool, Accessibility.UiTypeTool>();
        services.AddSingleton<ITool, Accessibility.UiScrollTool>();
        services.AddSingleton<ITool, Accessibility.UiKeyTool>();

        services.AddSingleton<ITool, ReadTool>();
        services.AddSingleton<ITool, GlobTool>();
        services.AddSingleton<ITool, EditTool>();
        services.AddSingleton<ITool, AnchorEditTool>();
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
        services.AddSingleton<ITool, DownloadTool>();
        services.AddSingleton<ITool, GetSecondOpinionTool>();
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
        services.AddSingleton<ITool, ConversationSummariesTool>();
        services.AddSingleton<ITool, ManageChatsTool>();
        services.AddSingleton<ITool, RebuildSearchIndexTool>();
        services.AddSingleton<ITool, DreamWriteTool>();
        services.AddSingleton<ITool, DreamReadTool>();
        services.AddSingleton<ITool, DreamListTool>();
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
        services.AddSingleton<IRemoteCommandHandler>(provider =>
            new DefaultRemoteCommandHandler(
                provider.GetRequiredService<DeviceIdentityService>(),
                provider.GetRequiredService<DeviceTopologyService>(),
                provider.GetRequiredService<IAutomatonControlService>(),
                provider.GetService<IRemoteConversationService>(),
                workingDirectory));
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
        // AndroidScreenViewCoordinator reuses the existing slave chat socket for screen view traffic.
        services.AddSingleton<AndroidScreenViewCoordinator>(sp =>
        {
            var coordinator = new AndroidScreenViewCoordinator(
                sp.GetRequiredService<DeviceIdentityService>(),
                sp.GetRequiredService<ConnectionRuntimeStatusService>(),
                sp.GetRequiredService<DeviceTopologyService>());
            coordinator.AttachTransport(sp.GetRequiredService<SlaveConnectionService>());
            return coordinator;
        });
        services.AddSingleton<IScreenViewCoordinator>(sp => sp.GetRequiredService<AndroidScreenViewCoordinator>());
        services.AddSingleton<ISlaveScreenViewTransport>(sp => sp.GetRequiredService<SlaveConnectionService>());
        // ScreenViewDisplayService handles decoding and displaying received screen frames
        services.AddSingleton<Automaton.UI.Services.ScreenViewDisplayService>();
        // SlaveConnectionService handles WebSocket connection to master.
        // No ScreenViewService is registered on Android, so screen-view messages
        // are routed through the EnvelopeReceived event to AndroidScreenViewCoordinator.
        services.AddSingleton<SlaveConnectionService>();
        services.AddSingleton<IConnectionRuntimeCoordinator, AndroidConnectionRuntimeCoordinator>();
        
        services.AddSingleton<MainWindowViewModel>(provider => 
            new MainWindowViewModel(provider, provider.GetRequiredService<LlmConfig>(), workingDirectory));
        
        return services.BuildServiceProvider();
    }

    private static void StartConnectionServices(IServiceProvider serviceProvider)
    {
        _ = serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>().ApplyCurrentConfigAsync();
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        // In Avalonia 12, validation plugins are handled differently.
        // DataAnnotationsValidationPlugin is no longer accessible via BindingPlugins.
    }

    private static void RegisterInAppExceptionHandlers()
    {
        if (_exceptionHandlersRegistered)
        {
            return;
        }

        _exceptionHandlersRegistered = true;

        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception exception)
            {
                AppErrorReporter.Report("Unhandled App Exception", exception);
            }
            else
            {
                AppErrorReporter.ReportMessage("Unhandled App Exception", "A non-exception object was thrown.", eventArgs.ExceptionObject?.ToString());
            }
        };

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            AppErrorReporter.Report("Unobserved Task Exception", eventArgs.Exception);
            eventArgs.SetObserved();
        };
    }
}
