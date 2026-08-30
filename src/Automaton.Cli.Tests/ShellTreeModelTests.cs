using Automaton.Cli.Shell;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Tests for the pure tree-model logic: node lookup, thread lookup, and
/// selection mapping. These helpers are DB-free and deterministic, so they
/// are the safe core to lock down before the AppShell decomposition.
/// </summary>
public class ShellTreeModelTests
{
    private static ProjectsTreeItem ThreadNode(string key, string projectId, string threadId) =>
        new(
            key: key,
            displayName: $"Thread {threadId}",
            nodeType: ProjectsTreeNodeType.LocalThread,
            projectId: projectId,
            threadId: threadId,
            stateFilePath: $"{threadId}.json",
            canOpen: true);

    private static ProjectsTreeItem NewThreadNode(string key, string projectId) =>
        new(
            key: key,
            displayName: "+ New Thread",
            nodeType: ProjectsTreeNodeType.NewThread,
            projectId: projectId,
            isCreateNewThread: true);

    private static ProjectsTreeItem RemoteDeviceNode(string deviceId) =>
        new(
            key: deviceId,
            displayName: deviceId,
            nodeType: ProjectsTreeNodeType.RemoteDevice,
            remoteDeviceId: deviceId,
            remoteDeviceName: deviceId,
            canOpen: true);

    private static ProjectsTreeItem TopLevelNode(string action) =>
        new(
            key: action,
            displayName: action,
            nodeType: ProjectsTreeNodeType.TopLevel,
            topLevelAction: action,
            canOpen: true);

    /// <summary>
    /// Builds a representative tree:
    ///   Project p1 ── thread t1, "+ New Thread"
    ///   Project p2 ── thread t2
    ///   Device d1
    ///   Inbox (top-level)
    /// </summary>
    private static List<ProjectsTreeItem> BuildSampleTree()
    {
        var p1 = new ProjectsTreeItem("p1", "Project 1", ProjectsTreeNodeType.Project, projectId: "p1");
        p1.Children.Add(ThreadNode("t1", "p1", "t1"));
        p1.Children.Add(NewThreadNode("p1-new", "p1"));

        var p2 = new ProjectsTreeItem("p2", "Project 2", ProjectsTreeNodeType.Project, projectId: "p2");
        p2.Children.Add(ThreadNode("t2", "p2", "t2"));

        return
        [
            p1,
            p2,
            RemoteDeviceNode("d1"),
            TopLevelNode("Inbox"),
        ];
    }

    // --- FindNode ---

    [Fact]
    public void FindNode_FindsNestedNode_CaseInsensitive()
    {
        var roots = BuildSampleTree();

        var match = ShellTreeModel.FindNode(roots, "T1");

        Assert.NotNull(match);
        Assert.Equal("t1", match!.Key);
    }

    [Fact]
    public void FindNode_ReturnsNull_WhenMissing()
    {
        var roots = BuildSampleTree();

        Assert.Null(ShellTreeModel.FindNode(roots, "does-not-exist"));
    }

    [Fact]
    public void FindNode_ReturnsNull_ForEmptyList()
    {
        Assert.Null(ShellTreeModel.FindNode([], "anything"));
    }

    // --- FindByThread ---

    [Fact]
    public void FindByThread_FindsLocalThread_ByThreadId()
    {
        var roots = BuildSampleTree();

        var match = ShellTreeModel.FindByThread(roots, "t2");

        Assert.NotNull(match);
        Assert.Equal("t2", match!.ThreadId);
        Assert.Equal("p2", match.ProjectId);
    }

    [Fact]
    public void FindByThread_ReturnsNull_WhenNoMatchingThread()
    {
        var roots = BuildSampleTree();

        Assert.Null(ShellTreeModel.FindByThread(roots, "t999"));
    }

    [Fact]
    public void FindByThread_IgnoresNonThreadNodes()
    {
        // The "+ New Thread" node carries project id but is not a local thread.
        var roots = BuildSampleTree();

        Assert.Null(ShellTreeModel.FindByThread(roots, "p1"));
    }

    // --- FindNewThreadForProject ---

    [Fact]
    public void FindNewThreadForProject_FindsNewThreadChild()
    {
        var roots = BuildSampleTree();

        var match = ShellTreeModel.FindNewThreadForProject(roots, "p1");

        Assert.NotNull(match);
        Assert.True(match!.IsCreateNewThread);
        Assert.Equal("p1", match.ProjectId);
    }

    [Fact]
    public void FindNewThreadForProject_ReturnsNull_WhenProjectHasNone()
    {
        // p2 has no "+ New Thread" child.
        var roots = BuildSampleTree();

        Assert.Null(ShellTreeModel.FindNewThreadForProject(roots, "p2"));
    }

    [Fact]
    public void BuildTopLevelRoot_InboxLeaf_ShowsUnreadBadge_WhenCountIsPositive()
    {
        var roots = new List<ProjectsTreeItem>();

        ShellTreeModel.BuildTopLevelRoot(roots, inboxUnreadCount: 3);

        var inbox = ShellTreeModel.FindNode(roots, "page:inbox");
        Assert.NotNull(inbox);
        Assert.Equal(ProjectsTreeNodeType.TopLevel, inbox!.NodeType);
        Assert.Equal("Inbox (3)", inbox.DisplayName);
        Assert.Equal("inbox", inbox.TopLevelAction);
    }

    [Fact]
    public void BuildTopLevelRoot_InboxLeaf_HidesBadge_WhenCountIsZeroOrNull()
    {
        var withZero = new List<ProjectsTreeItem>();
        ShellTreeModel.BuildTopLevelRoot(withZero, inboxUnreadCount: 0);
        Assert.Equal("Inbox", ShellTreeModel.FindNode(withZero, "page:inbox")!.DisplayName);

        var withNull = new List<ProjectsTreeItem>();
        ShellTreeModel.BuildTopLevelRoot(withNull, inboxUnreadCount: null);
        Assert.Equal("Inbox", ShellTreeModel.FindNode(withNull, "page:inbox")!.DisplayName);
    }

    [Fact]
    public void Build_WithoutCount_DefaultsToPlainInboxLabel()
    {
        // The 2-arg overload (used before the badge existed) must not show a badge.
        var roots = new List<ProjectsTreeItem>();

        ShellTreeModel.BuildTopLevelRoot(roots);

        Assert.Equal("Inbox", ShellTreeModel.FindNode(roots, "page:inbox")!.DisplayName);
    }

    // --- ToSelection ---

    [Fact]
    public void ToSelection_ReturnsNull_ForNullNode()
    {
        Assert.Null(ShellTreeModel.ToSelection(null));
    }

    [Fact]
    public void ToSelection_ReturnsNull_ForNonOpenableNode()
    {
        var project = new ProjectsTreeItem("p1", "Project 1", ProjectsTreeNodeType.Project, projectId: "p1");

        Assert.Null(ShellTreeModel.ToSelection(project));
    }

    [Fact]
    public void ToSelection_ReturnsNull_ForNewThreadNode()
    {
        var newThread = NewThreadNode("p1-new", "p1");

        Assert.Null(ShellTreeModel.ToSelection(newThread));
    }

    [Fact]
    public void ToSelection_MapsLocalThread()
    {
        var thread = ThreadNode("t1", "p1", "t1");

        var selection = ShellTreeModel.ToSelection(thread);

        Assert.NotNull(selection);
        Assert.Equal("p1", selection!.ProjectId);
        Assert.Equal("t1", selection.ThreadId);
        Assert.Equal("t1.json", selection.StateFilePath);
        Assert.False(selection.IsCreateNewThread);
        Assert.False(selection.IsTopLevel);
    }

    [Fact]
    public void ToSelection_MapsRemoteDevice()
    {
        var device = RemoteDeviceNode("d1");

        var selection = ShellTreeModel.ToSelection(device);

        Assert.NotNull(selection);
        Assert.Equal("d1", selection!.RemoteDeviceId);
        Assert.Equal("d1", selection.RemoteDeviceName);
        Assert.Null(selection.ThreadId);
        Assert.False(selection.IsTopLevel);
    }

    [Fact]
    public void ToSelection_MapsTopLevel()
    {
        var inbox = TopLevelNode("Inbox");

        var selection = ShellTreeModel.ToSelection(inbox);

        Assert.NotNull(selection);
        Assert.Equal("Inbox", selection!.TopLevelAction);
        Assert.True(selection.IsTopLevel);
    }

    [Fact]
    public void BuildTopLevelRoot_adds_workspace_pages()
    {
        var roots = new List<ProjectsTreeItem>();
        ShellTreeModel.BuildTopLevelRoot(roots);

        var workspace = Assert.Single(roots);
        Assert.Equal("group:workspace", workspace.Key);
        Assert.Equal(ProjectsTreeNodeType.Group, workspace.NodeType);

        var pages = workspace.Children.Where(n => n.NodeType == ProjectsTreeNodeType.TopLevel).ToList();
        Assert.Equal(5, pages.Count);
        Assert.All(pages, p => Assert.True(p.CanOpen));

        // Inbox / Goals / Devices / Settings / Providers map to shell pages.
        var actions = pages.Select(p => p.TopLevelAction).ToList();
        Assert.Contains("inbox", actions);
        Assert.Contains("goals", actions);
        Assert.Contains("devices", actions);
        Assert.Contains("settings", actions);
        Assert.Contains("providers", actions);
        Assert.Contains(pages, p => p.TopLevelAction == "inbox");
        Assert.Contains(pages, p => p.TopLevelAction == "goals");
        Assert.Contains(pages, p => p.TopLevelAction == "devices");
        Assert.Contains(pages, p => p.TopLevelAction == "settings");
    }
}
