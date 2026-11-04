using Terminal.Gui;

namespace Automaton.Cli.Shell;

internal sealed partial class AppShell
{
    private void OnWorkspaceTreeAction(ProjectsTreeItem node, Key key)
    {
        if (_disposed || HasBlockingOverlay || node.RemoteDeviceId != null || string.IsNullOrWhiteSpace(node.ProjectId)) return;
        Task completion;
        if (node.NodeType == ProjectsTreeNodeType.LocalThread && !string.IsNullOrWhiteSpace(node.ThreadId))
        {
            if (key is not ((Key)'s' or (Key)'b' or (Key)'x' or (Key)'j' or (Key)'w' or (Key)'v' or (Key)'d')) return;
            if (!Chats.ActionCompletion.IsCompleted) { SetTreeStatus("A chat action is still pending."); return; }
            Chats.SetProject(node.ProjectId);
            NavigateCore("chats");
            Chats.InvokeTreeAction(node.ThreadId, node.ProjectId, key);
            completion = Chats.ActionCompletion;
        }
        else if (node.NodeType == ProjectsTreeNodeType.Project)
        {
            if (key is not ((Key)'s' or (Key)'v' or (Key)'d')) return;
            if (!Projects.ActionCompletion.IsCompleted) { SetTreeStatus("A project action is still pending."); return; }
            NavigateCore("projects");
            Projects.InvokeTreeAction(node.ProjectId, key);
            completion = Projects.ActionCompletion;
        }
        else return;
        _ = RefreshAfterActionAsync(completion);
    }

    private async Task RefreshAfterActionAsync(Task completion)
    {
        await completion.ConfigureAwait(false);
        RunOnUiThread(() => _treePane?.Refresh());
    }
}
