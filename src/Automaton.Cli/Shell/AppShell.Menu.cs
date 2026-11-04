using Terminal.Gui;
using Automaton.Cli.Services;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

internal sealed partial class AppShell
{
    internal Func<IReadOnlyList<CliReportTurnSnapshot>>? BackgroundReportTurns { get; set; }
    internal Action<CliReportTurnSnapshot>? StopBackgroundReport { get; set; }
    internal Func<Action?>? ChatOpeningCancellation { get; set; }
    internal Func<bool>? LocalToolsReadOnly { get; set; }
    internal Action<bool>? ChangeLocalToolsReadOnly { get; set; }
    private bool HasPageModal => Chat.HasModalUi || _contentHost?.Current is Automaton.Cli.Pages.ListPageBase { HasActiveDialog: true };
    private bool HasBlockingOverlay => HasPageModal || _navigationMenu != null || _treePane?.HasActionsMenu == true || _helpDialog?.Visible == true;
    private ShellActionMenu? _navigationMenu;
    private void ShowNavigationMenu()
    {
        if (_disposed || _top == null || HasBlockingOverlay) return;
        var prior = _top.MostFocused;
        var actions = new List<(string Title, Action Invoke)>();
        foreach (var (label, page) in new[] {
            ("Chat", "chat"), ("Workers", "workers"), ("Inbox", "inbox"), ("Calendar", "calendar"), ("Models", "models"),
            ("Projects", "projects"), ("Devices", "devices"), ("Settings / themes", "settings"),
            ("All chats", "chats"), ("Search chats", "search"), ("Local goals", "goals"), ("Local MCP servers", "mcp"), ("Tools and diagnostics", "capabilities"), ("Review changes", "review") })
        {
            if (_selectedPeerId != null && page is "chats" or "projects") continue;
            actions.Add((label, () => { if (page == "goals") Goals.SetProject(null); if (page == "chats") Chats.SetProject(null); NavigateCore(page); }));
        }
        actions.Add(("Choose chat model", () => { NavigateCore("chat"); Chat.HandleShellCommand(ShellCommand.ShowModelPicker); }));
        actions.Add(("Cycle reasoning level", () => { NavigateCore("chat"); Chat.HandleShellCommand(ShellCommand.CycleReasoningEffort); }));
        if (_selectedPeerId == null && LocalToolsReadOnly != null && ChangeLocalToolsReadOnly != null)
        {
            var readOnly = LocalToolsReadOnly();
            actions.Add((readOnly ? "Local chat tools: read-only (use standard)" : "Local chat tools: standard (use read-only)", () => ChangeLocalToolsReadOnly(!readOnly)));
        }
        if (ChatOpeningCancellation?.Invoke() is { } cancelOpening) actions.Add(("Cancel opening chat", cancelOpening));
        foreach (var turn in BackgroundReportTurns?.Invoke() ?? [])
        {
            var target = turn;
            actions.Add(($"Stop report: {Automaton.Cli.Pages.SearchPage.Clean(turn.Name, 60)} [{turn.Id[..Math.Min(8, turn.Id.Length)]}]", () => StopBackgroundReport?.Invoke(target)));
        }
        if (Chat.ReplySuggestion != null)
        {
            actions.Add(("Use suggested reply", () => Chat.UseReplySuggestion()));
            actions.Add(("Dismiss suggested reply", Chat.InvalidateReplySuggestion));
        }
        actions.Add((_treeVisible ? "Hide tree" : "Show tree", ToggleTreeVisibility));
        actions.Add(("Narrower tree", () => AdjustTreePaneWidth(-2)));
        actions.Add(("Wider tree", () => AdjustTreePaneWidth(2)));
        actions.Add(("Help", ToggleHelpDialog));
        if (Chat.CanManageAttachments) actions.Add(("Chat attachments", () => { NavigateCore("chat"); Chat.ShowAttachmentManager(); }));
        actions.Add(("Quit", RequestStop));
        var top = _top;
        _navigationMenu = new ShellActionMenu("Automaton — Menu", actions, () =>
        {
            var menu = _navigationMenu; _navigationMenu = null;
            if (menu != null) { top.Remove(menu); menu.Dispose(); }
            if (!_disposed && ReferenceEquals(top, Tui.Top)) prior?.SetFocus();
        }, () => !HasPageModal && _treePane?.HasActionsMenu != true && _helpDialog?.Visible != true);
        top.Add(_navigationMenu); top.BringSubviewToFront(_navigationMenu); _navigationMenu.FocusChoices();
    }
}
