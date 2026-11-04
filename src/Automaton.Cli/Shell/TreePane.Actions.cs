using Terminal.Gui;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

internal sealed partial class TreePane
{
    internal Func<bool>? CanShowActions { get; set; }
    internal Func<bool>? CanInvokeActions { get; set; }
    internal bool HasActionsMenu => _actionsMenu != null;
    internal View? ActionsMenuView => _actionsMenu;
    internal event Action<string>? DeviceDetailsRequested;
    internal event Action<string>? ActionStatus;
    internal event Action<ProjectsTreeItem, Key>? WorkspaceActionRequested;
    internal event Action<ProjectsTreeItem>? RemoteRenameRequested;
    internal event Action<ProjectsTreeItem>? RemoteCreateRequested;
    private void ShowActions()
    {
        if (_actionsMenu != null || Tui.Top == null || CanShowActions?.Invoke() == false) return;
        var selected = _tree.SelectedObject;
        var create = GetNewThreadSelection();
        var actions = new List<(string Title, Action Invoke)>();
        if (selected != null)
        {
            if (!string.IsNullOrWhiteSpace(selected.RemoteDeviceId))
            {
                var deviceId = selected.RemoteDeviceId;
                actions.Add(("Device details", () => DeviceDetailsRequested?.Invoke(deviceId)));
                actions.Add(("Refresh this device", () =>
                {
                    try
                    {
                        ActionStatus?.Invoke(_remoteCache?.RequestDeviceTree(deviceId) == true
                            ? "Requested selected device's tree." : "Device is offline or its tree service is unavailable.");
                    }
                    catch (Exception ex) { ActionStatus?.Invoke($"Could not refresh device: {ex.Message}"); }
                }));
            }
            if (selected.CanOpen) actions.Add((selected.IsCreateNewThread ? "New chat" : "Open", () => Activate(selected)));
            if (selected.NodeType == ProjectsTreeNodeType.RemoteThread && selected.RemoteDeviceId != null)
                actions.Add(("Rename remote chat", () => RemoteRenameRequested?.Invoke(selected)));
            if (selected.NodeType is ProjectsTreeNodeType.RemoteProject or ProjectsTreeNodeType.RemoteThread &&
                selected.RemoteDeviceId != null && selected.ProjectId != null)
                actions.Add(("New remote chat", () => RemoteCreateRequested?.Invoke(selected)));
            if (selected.RemoteDeviceId == null && selected.NodeType == ProjectsTreeNodeType.LocalThread)
            {
                foreach (var action in new (string Title, Key Key)[] { ("Rename", (Key)'s'), ("Clone", (Key)'b'), ("Archive / restore", (Key)'x'),
                    ("History", (Key)'j'), ("Export JSON", (Key)'w'), ("Details", (Key)'v'), ("Delete", (Key)'d') })
                    actions.Add((action.Title, () => WorkspaceActionRequested?.Invoke(selected, action.Key)));
            }
            if (selected.RemoteDeviceId == null && selected.NodeType == ProjectsTreeNodeType.Project)
            {
                foreach (var action in new (string Title, Key Key)[] { ("Rename", (Key)'s'), ("Details", (Key)'v'), ("Unregister empty project", (Key)'d') })
                    actions.Add((action.Title, () => WorkspaceActionRequested?.Invoke(selected, action.Key)));
            }
            if (create != null && !selected.IsCreateNewThread) actions.Add(("New chat", () => NodeActivated?.Invoke(create)));
            if (selected.RemoteDeviceId == null && !string.IsNullOrWhiteSpace(selected.ProjectId))
            {
                actions.Add(("Project chats", () => NodeActivated?.Invoke(new ProjectsTreeSelection
                    { TopLevelAction = "chats", ProjectId = selected.ProjectId, ProjectName = selected.ProjectName })));
                actions.Add(("Project goals", () => NodeActivated?.Invoke(new ProjectsTreeSelection
                    { TopLevelAction = "goals", ProjectId = selected.ProjectId, ProjectName = selected.ProjectName })));
            }
            if (selected.Children.Count > 0)
                actions.Add((_tree.IsExpanded(selected) ? "Collapse" : "Expand", () => ActivateBranch(selected)));
        }
        actions.Add(("Refresh tree", Refresh));
        var top = Tui.Top;
        _actionsMenu = new ShellActionMenu("Tree — Actions", actions, () =>
        {
            var menu = _actionsMenu; _actionsMenu = null;
            if (menu != null) { top.Remove(menu); menu.Dispose(); }
            if (ReferenceEquals(top, Tui.Top)) _tree.SetFocus();
        }, () => CanInvokeActions?.Invoke() != false);
        top.Add(_actionsMenu); top.BringSubviewToFront(_actionsMenu); _actionsMenu.FocusChoices();
    }

    private void ActivateBranch(ProjectsTreeItem node)
    {
        if (_tree.IsExpanded(node)) _tree.Collapse(node); else _tree.Expand(node);
        _tree.SetNeedsDisplay();
    }

    internal bool HandleMenuKey(View.KeyEventEventArgs args)
    {
        if (_actionsMenu == null) return false;
        args.Handled = true; _actionsMenu.ProcessKey(args.KeyEvent); return true;
    }

    internal void CloseActions() => _actionsMenu?.CloseMenu();
}
