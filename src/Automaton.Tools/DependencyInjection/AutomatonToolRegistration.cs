using Automaton.Core.Interfaces;
using Automaton.Core.Services;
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

        // ── memory, history and calendar ──
        services.AddSingleton<ITool, RememberTool>();
        services.AddSingleton<ITool, RememberGlobalTool>();
        services.AddSingleton<ITool, GetConversationTool>();
        services.AddSingleton<ITool, RebuildSearchIndexTool>();
        services.AddSingleton<ITool, CalendarControlTool>();
        services.AddSingleton<ITool, DreamWriteTool>();
        services.AddSingleton<ITool, DreamReadTool>();
        services.AddSingleton<ITool, DreamListTool>();

        // ── interaction ──
        services.AddSingleton<ITool, QuestionTool>();
        services.AddSingleton<ITool, GetSecondOpinionTool>();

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

        AutomatonDebug.Log($"AutomatonToolRegistration.AddAutomatonTools: Exit - uiTools={options.IncludeUiTools}, webViewTools={options.IncludeWebViewTools}");
        return services;
    }
}
