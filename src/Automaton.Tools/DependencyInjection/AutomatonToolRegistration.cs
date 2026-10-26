using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Automaton.Tools.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Tools.DependencyInjection;

/// <summary>
/// Which optional tool groups a head wants on top of the always-available set.
/// Both groups need a runtime service that only some heads can supply, so they are
/// opt-in rather than silently dropped.
/// </summary>
public sealed class AutomatonToolsetOptions
{
    /// <summary>
    /// Runtime widget tools. Require <see cref="IRuntimeUiService"/>, which only a head
    /// with an interactive surface can provide.
    /// </summary>
    public bool IncludeUiTools { get; set; }

    /// <summary>
    /// Browser automation tools. Require <see cref="IRuntimeWebViewService"/> and, with
    /// it, a browser stack - which is why a lightweight head may leave them out.
    /// </summary>
    public bool IncludeWebViewTools { get; set; }

    /// <summary>
    /// Desktop computer-use tools: grid-labelled screenshots plus mouse and keyboard
    /// injection. Windows-only, and off unless a head asks for them — these drive the
    /// operator's real machine, so they are never something a process gets by default.
    /// See XCU.md.
    /// </summary>
    public bool IncludeComputerUseTools { get; set; }
}

/// <summary>
/// The single canonical tool list.
///
/// Every head used to register tools by hand, and the copies had already drifted: the
/// desktop had Syslog and two WebView tools the CLI lacked, the CLI had DownloadTool the
/// desktop lacked, and PowerShellTool was registered nowhere at all. That drift is
/// tolerable while a conversation only ever runs on the head that owns it. It stops being
/// tolerable once a chat can execute in a separate host process, because then the tools a
/// chat has depend on which process happened to run it. See XPSEP.md.
/// </summary>
public static class AutomatonToolRegistration
{
    /// <summary>
    /// Registers the tools every head shares, plus whichever optional groups the caller
    /// asks for. Tools that genuinely cannot leave their head - the Syslog pair, which
    /// drive an Avalonia window - stay registered by that head and are deliberately not
    /// listed here.
    /// </summary>
    /// <summary>
    /// The goal tracking tools (GOALSUPDATE.md 6.1), in one place because the desktop and
    /// Android heads keep their own tool lists and must not drift from the headless one.
    /// Only chats created after these were registered have them; set_goals, get_goals,
    /// update_goals and delete_goals stay for the chats that do not.
    /// </summary>
    public static IServiceCollection AddGoalTrackingTools(this IServiceCollection services)
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.AddSingleton<ITool, GoalStatusTool>();
        services.AddSingleton<ITool, GoalFocusTool>();
        services.AddSingleton<ITool, GoalTaskTool>();
        services.AddSingleton<ITool, GoalTaskEditTool>();
        services.AddSingleton<ITool, GoalCriterionTool>();
        services.AddSingleton<ITool, GoalCriterionEditTool>();
        services.AddSingleton<ITool, GoalCheckTool>();
        services.AddSingleton<ITool, GoalNoteTool>();
        services.AddSingleton<ITool, GoalJournalTool>();
        services.AddSingleton<ITool, GoalCompleteTool>();

        // Registered everywhere, offered only to Director workers: the turn processor withholds
        // it from every other conversation.
        services.AddSingleton<ITool, ReportOutcomeTool>();
        AutomatonDebug.Log("AutomatonToolRegistration.AddGoalTrackingTools: 10 goal tracking tools and report_outcome registered");
        return services;
    }

    public static IServiceCollection AddAutomatonTools(
        this IServiceCollection services,
        AutomatonToolsetOptions? options = null)
    {
        AutomatonDebug.Log("AutomatonToolRegistration.AddAutomatonTools: Entry");

        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        options ??= new AutomatonToolsetOptions();

        // ── reading and editing ──
        services.AddSingleton<ITool, ReadTool>();
        services.AddSingleton<ITool, GlobTool>();
        services.AddSingleton<ITool, WriteTool>();
        services.AddSingleton<ITool, EditTool>();
        services.AddSingleton<ITool, AnchorEditTool>();
        services.AddSingleton<ITool, FuzzyEditTool>();
        services.AddSingleton<ITool, ApplyUnifiedDiffTool>();
        services.AddSingleton<ITool, CSharpAstEditTool>();

        // ── execution ──
        services.AddSingleton<ITool, ShellTool>();
        services.AddSingleton<ITool, CSharpScriptTool>();
        services.AddSingleton<ITool, ProcessStatusTool>();
        services.AddSingleton<ITool, ProcessWaitTool>();
        services.AddSingleton<ITool, ProcessCancelTool>();
        services.AddSingleton<ITool, SshExecTool>();

        // ── network ──
        services.AddSingleton<ITool, WebFetchTool>();
        services.AddSingleton<ITool, DownloadTool>();

        // ── automaton loop and goals ──
        services.AddSingleton<ITool, StartAutomatonTool>();
        services.AddSingleton<ITool, StopAutomatonTool>();
        services.AddSingleton<ITool, SetGoalsTool>();
        services.AddSingleton<ITool, GetGoalsTool>();
        services.AddSingleton<ITool, UpdateGoalsTool>();
        services.AddSingleton<ITool, DeleteGoalsTool>();

        services.AddGoalTrackingTools();

        // ── memory, history and calendar ──
        services.AddSingleton<ITool, RememberTool>();
        services.AddSingleton<ITool, RememberGlobalTool>();
        services.AddSingleton<ITool, GetConversationTool>();
        services.AddSingleton<ITool, ConversationSummariesTool>();
        services.AddSingleton<ITool, ManageChatsTool>();
        services.AddSingleton<ITool, RebuildSearchIndexTool>();
        services.AddSingleton<ITool, CalendarControlTool>();
        services.AddSingleton<ITool, DreamWriteTool>();
        services.AddSingleton<ITool, DreamReadTool>();
        services.AddSingleton<ITool, DreamListTool>();

        // ── interaction ──
        services.AddSingleton<ITool, QuestionTool>();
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

        if (options.IncludeUiTools)
        {
            services.AddSingleton<ITool, UiTreeGetTool>();
            services.AddSingleton<ITool, UiWidgetCreateTool>();
            services.AddSingleton<ITool, UiWidgetUpdateTool>();
            services.AddSingleton<ITool, UiWidgetRemoveTool>();
        }

        if (options.IncludeWebViewTools)
        {
            services.AddSingleton<ITool, WebViewOpenTool>();
            services.AddSingleton<ITool, WebViewNavigateTool>();
            services.AddSingleton<ITool, WebViewEvalTool>();
            services.AddSingleton<ITool, WebViewSnapshotTool>();
            services.AddSingleton<ITool, WebViewStatusTool>();
            services.AddSingleton<ITool, WebViewDomQueryTool>();
            services.AddSingleton<ITool, WebViewClickTool>();
            services.AddSingleton<ITool, WebViewTypeTool>();
            services.AddSingleton<ITool, WebViewScrollTool>();
            services.AddSingleton<ITool, WebViewCloseTool>();
            services.AddSingleton<ITool, WebViewSubmitTool>();
            services.AddSingleton<ITool, WebViewWaitForTool>();
        }

        var computerUseRegistered = false;

        if (options.IncludeComputerUseTools)
        {
            computerUseRegistered = services.AddComputerUseTools();
        }

        AutomatonDebug.Log($"AutomatonToolRegistration.AddAutomatonTools: Exit - uiTools={options.IncludeUiTools}, webViewTools={options.IncludeWebViewTools}, computerUseTools={computerUseRegistered}");
        return services;
    }

    /// <summary>
    /// Registers the desktop computer-use stack, or logs why it could not be.
    ///
    /// The capture and input services are Win32 to the core, so on anything else the
    /// right outcome is that the tools are simply absent from the model's toolset —
    /// better than a tool that exists and fails on every call.
    /// </summary>
    public static bool AddComputerUseTools(this IServiceCollection services)
    {
        AutomatonDebug.Log("AutomatonToolRegistration.AddComputerUseTools: Entry");

        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.LogWarning($"AutomatonToolRegistration.AddComputerUseTools: Exit - computer use was requested but this is {Environment.OSVersion.Platform}, and desktop capture and input are Windows-only. Tools not registered.");
            return false;
        }

        services.AddSingleton<DesktopCaptureService>();
        services.AddSingleton<GridOverlayRenderer>();
        services.AddSingleton<DesktopInputService>();
        services.AddSingleton<ComputerUseSession>();
        AddVps(services);

        services.AddSingleton<ITool, ComputerUseBeginTool>();
        services.AddSingleton<ITool, ComputerUseEndTool>();
        services.AddSingleton<ITool, ComputerUseScreensTool>();
        services.AddSingleton<ITool, ComputerUseGridTool>();
        services.AddSingleton<ITool, ComputerUseZoomOutTool>();
        services.AddSingleton<ITool, ComputerUseScreenshotTool>();
        services.AddSingleton<ITool, ComputerUseClickTool>();
        services.AddSingleton<ITool, ComputerUseMoveTool>();
        services.AddSingleton<ITool, ComputerUseDragTool>();
        services.AddSingleton<ITool, ComputerUseScrollTool>();
        services.AddSingleton<ITool, ComputerUseTypeTool>();
        services.AddSingleton<ITool, ComputerUseKeyTool>();
        services.AddSingleton<ITool, ComputerUseFocusWindowTool>();
        services.AddSingleton<ITool, ComputerUseFindTextTool>();
        services.AddSingleton<ITool, ComputerUsePeekTool>();
        services.AddSingleton<ITool, ComputerUseClickAtTool>();
        services.AddSingleton<ITool, VpsTool>();

        AutomatonDebug.Log("AutomatonToolRegistration.AddComputerUseTools: Exit - 16 computer-use tools and the vps tool registered");
        return true;
    }

    /// <summary>
    /// The model's own computer (XVPS.md). Always registered on Windows: it reports plainly when
    /// VirtualBox or the machine is missing, at the moment a chat asks for it. A method of its own
    /// so its factories are marked Windows-only, as their types are.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AddVps(IServiceCollection services)
    {
        // One instance for both: its lock keeps a cu_begin start and a vps reset from crossing.
        // Its settings (Settings, VPS): the machine name is read once here, so a new one applies
        // after a restart; whether it is offered and the guest login are read live.
        services.AddSingleton<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>(sp =>
        {
            var configService = sp.GetService<IConfigService>();
            Automaton.Core.Models.VpsConfig? Live()
            {
                return configService?.LoadOrCreateConfig()?.Vps;
            }

            var name = Live()?.MachineName;
            return new Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps(
                string.IsNullOrWhiteSpace(name) ? Automaton.Core.Models.VpsConfig.DefaultMachineName : name,
                Live);
        });
        services.AddSingleton<IVpsConnector>(sp => sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>());
        // Take control / Give back. The conversation service is resolved when it is needed, not
        // here: it needs the tools, so taking it now would be a circular dependency.
        services.AddSingleton(sp => new Automaton.Core.Services.ComputerUse.VirtualBox.VpsHandover(
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>(),
            sp.GetRequiredService<ComputerUseSession>(),
            () => sp.GetService<IRemoteConversationService>()));
        // One picture source for every viewer - the desktop's Computer pane and each phone (XADVPS.md).
        services.AddSingleton(sp => new Automaton.Core.Services.ComputerUse.VirtualBox.VpsScreenWatcher(
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>(),
            TimeSpan.FromMilliseconds(250)));
        // One sound source for every listener - the Computer pane's speaker and each phone's (XVPSAUDIO).
        services.AddSingleton(sp => new Automaton.Core.Services.ComputerUse.VirtualBox.VpsAudioStream(
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>()));
        // The VPS for Director clients; the desktop hands it its Director transports at start-up.
        services.AddSingleton(sp => new Automaton.Core.Services.ComputerUse.VirtualBox.VpsRemoteViewer(
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VirtualBoxVps>(),
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VpsHandover>(),
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VpsScreenWatcher>(),
            sp.GetRequiredService<Automaton.Core.Services.ComputerUse.VirtualBox.VpsAudioStream>(),
            sp.GetRequiredService<ComputerUseSession>()));
    }
}
