using Automaton.Core.Interfaces;
using Automaton.Tools.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Cli.Services;

internal sealed record CliBuiltinTool(string Id, Func<IServiceProvider, Func<ITool>, ITool> Create);

/// <summary>One CLI-only source for built-in registration and static host capabilities.</summary>
internal static class CliToolCatalog
{
    internal static IReadOnlyList<CliBuiltinTool> Builtins { get; } = Array.AsReadOnly(new[]
    {
        Tool<ReadTool>("read"), Tool<GlobTool>("glob"), Tool<EditTool>("edit"), Tool<AnchorEditTool>("anchor_edit"),
        Tool<FuzzyEditTool>("fuzzy_edit"), Tool<ApplyUnifiedDiffTool>("apply_unified_diff"), Tool<CSharpAstEditTool>("csharp_ast_edit"),
        Tool<CliCSharpScriptTool>("csharp_script"), Tool<CliShellTool>("shell"), Process("status"), Process("wait"), Process("cancel"),
        Tool<SshExecTool>("ssh_exec"), Tool<WebFetchTool>("webfetch"), Tool<DownloadTool>("download"),
        Tool<StartAutomatonTool>("start_automaton"), Tool<StopAutomatonTool>("stop_automaton"),
        Tool<SetGoalsTool>("set_goals"), Tool<GetGoalsTool>("get_goals"), Tool<UpdateGoalsTool>("update_goals"), Tool<DeleteGoalsTool>("delete_goals"),
        Tool<GoalStatusTool>("goal_status"), Tool<GoalFocusTool>("goal_focus"), Tool<GoalTaskTool>("goal_task"), Tool<GoalTaskEditTool>("goal_task_edit"),
        Tool<GoalCriterionTool>("goal_criterion"), Tool<GoalCriterionEditTool>("goal_criterion_edit"), Tool<GoalCheckTool>("goal_check"),
        Tool<GoalNoteTool>("goal_note"), Tool<GoalJournalTool>("goal_journal"), Tool<GoalCompleteTool>("goal_complete"), Tool<ReportOutcomeTool>("report_outcome"),
        Tool<TaskListTool>("task_list"), Tool<CalendarControlTool>("calendar_control"), Tool<QuestionTool>("question"),
        new CliBuiltinTool("background_worker", (_, worker) => worker()), Tool<WriteTool>("write"), Tool<GetSecondOpinionTool>("get_second_opinion"),
        Tool<UiTreeGetTool>("ui_tree_get"), Tool<UiWidgetCreateTool>("ui_widget_create"), Tool<UiWidgetUpdateTool>("ui_widget_update"), Tool<UiWidgetRemoveTool>("ui_widget_remove"),
        Tool<RememberTool>("remember"), Tool<RememberGlobalTool>("remember_global"), Tool<GetConversationTool>("get_conversation"),
        Tool<ConversationSummariesTool>("conversation_summaries"), Tool<ManageChatsTool>("manage_chats"), Tool<RebuildSearchIndexTool>("rebuild_search_index"),
        Tool<DreamWriteTool>("dream_write"), Tool<DreamReadTool>("dream_read"), Tool<DreamListTool>("dream_list"),
        Browser<WebViewOpenTool>("webview_open"), Browser<WebViewNavigateTool>("webview_navigate"), Browser<WebViewEvalTool>("webview_eval_js"),
        Browser<WebViewSnapshotTool>("webview_snapshot"), Browser<WebViewStatusTool>("webview_status"), Browser<WebViewDomQueryTool>("webview_dom_query"),
        Browser<WebViewClickTool>("webview_click"), Browser<WebViewTypeTool>("webview_type"), Browser<WebViewScrollTool>("webview_scroll"),
        Browser<WebViewCloseTool>("webview_close"), Browser<WebViewSubmitTool>("webview_submit"), Browser<WebViewWaitForTool>("webview_wait_for")
    });

    private static readonly HashSet<string> InteractiveOnly = new([
        "start_automaton", "stop_automaton", "background_worker", "process_status", "process_wait", "process_cancel",
        "ui_tree_get", "ui_widget_create", "ui_widget_update", "ui_widget_remove"], StringComparer.Ordinal);

    internal static bool SupportsRun(string id) => id != "report_outcome" && !InteractiveOnly.Contains(id);

    internal static void Register(IServiceCollection services, Func<ITool> worker)
    {
        foreach (var definition in Builtins)
            services.AddSingleton<ITool>(provider =>
            {
                var tool = definition.Create(provider, worker);
                if (tool.Id != definition.Id) throw new InvalidOperationException("The CLI tool catalogue does not match its implementation: " + definition.Id);
                return tool;
            });
    }

    private static CliBuiltinTool Tool<T>(string id) where T : class, ITool
        => new(id, (provider, _) => ActivatorUtilities.CreateInstance<T>(provider));
    private static CliBuiltinTool Browser<T>(string id) where T : class, ITool
        => new(id, (provider, _) => new CliBrowserTool(ActivatorUtilities.CreateInstance<T>(provider)));
    private static CliBuiltinTool Process(string action)
        => new("process_" + action, (provider, _) => new CliProcessTool(provider.GetRequiredService<CliBackgroundProcesses>(), action));
}
