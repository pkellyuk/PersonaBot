using System.Collections.Generic;
using System.Linq;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Tests for tree construction, lookup and selection mapping. Lookup helpers
/// are pure; full construction also reads local projects. Fault injection
/// verifies that local storage failures cannot remove peer navigation.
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
    public void BuildTopLevelRoot_exposes_desktop_destinations_without_a_workspace_wrapper()
    {
        var roots = new List<ProjectsTreeItem>();
        ShellTreeModel.BuildTopLevelRoot(roots);

        Assert.DoesNotContain(roots, node => node.Key == "group:workspace");
        var tools = Assert.Single(roots, node => node.Key == "group:tools");
        Assert.Equal(new[] { "chats", "search", "mcp", "capabilities", "review", "goals" }, tools.Children.Select(node => node.TopLevelAction));
        var pages = Flatten(roots).Where(n => n.NodeType == ProjectsTreeNodeType.TopLevel).ToList();
        Assert.Equal(10, pages.Count);
        Assert.All(pages, p => Assert.True(p.CanOpen));

        // Inbox / Goals / Calendar / Models / Settings map to workspace pages. Devices has
        // its own top-level branch in the full tree.
        var actions = pages.Select(p => p.TopLevelAction).ToList();
        Assert.Contains("mcp", actions);
        Assert.Contains("inbox", actions);
        Assert.Contains("goals", actions);
        Assert.Contains("calendar", actions);
        Assert.Contains("models", actions);
        Assert.Contains("settings", actions);
        Assert.Contains("chats", actions);
        Assert.Contains("search", actions);
        Assert.Contains(pages, p => p.TopLevelAction == "inbox");
        Assert.Contains(pages, p => p.TopLevelAction == "goals");
        Assert.Contains(pages, p => p.TopLevelAction == "calendar");
        Assert.Contains(pages, p => p.TopLevelAction == "models");
        Assert.Contains(pages, p => p.TopLevelAction == "settings");
    }

    [Fact]
    public void BuildTopLevelRoot_secondary_tools_do_not_expand_by_default()
    {
        var roots = new List<ProjectsTreeItem>();
        ShellTreeModel.BuildTopLevelRoot(roots);

        Assert.All(Flatten(roots), node => Assert.False(node.ExpandByDefault));
    }

    [Fact]
    public void Build_primary_order_matches_supported_desktop_pages_and_keeps_management_reachable()
    {
        var roots = ShellTreeModel.Build(null, null);
        Assert.Equal(new[] { "Inbox", "Calendar", "Models", "Projects", "Devices", "Tools", "Settings" }, roots.Select(node => node.DisplayName));
        Assert.True(ShellTreeModel.FindNode(roots, "group:projects")!.ExpandByDefault);
        Assert.True(ShellTreeModel.FindNode(roots, "group:devices")!.ExpandByDefault);
        Assert.Equal("projects", ShellTreeModel.ToSelection(ShellTreeModel.FindNode(roots, "page:projects"))!.TopLevelAction);
        Assert.Equal("devices", ShellTreeModel.ToSelection(ShellTreeModel.FindNode(roots, "page:devices"))!.TopLevelAction);
        Assert.All(new[] { "inbox", "calendar", "models", "settings" }, page => Assert.Contains(roots, node => node.TopLevelAction == page));
    }

    [Fact]
    public void Build_adds_one_desktop_style_devices_branch_with_overview()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);

        var roots = ShellTreeModel.Build(null, topology);

        var devices = Assert.Single(roots, root => root.Key == "group:devices");
        var overview = Assert.Single(devices.Children, child => child.Key == "page:devices");
        var peer = Assert.Single(devices.Children, child => child.Key == "device:d1");
        Assert.Equal("devices", overview.TopLevelAction);
        Assert.True(overview.CanOpen);
        Assert.False(peer.CanOpen);
        Assert.DoesNotContain(roots, root => root.Key is "group:remote-sessions" or "group:discovered-devices");
    }

    [Fact]
    public void Build_adds_remote_thread_children_under_discovered_device()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);

        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [],
            Threads =
            [
                new RemoteTreeThreadItem { Id = "t1", Name = "Chat One", ProjectId = "p1", ProjectName = "Proj" },
            ]
        });

        var roots = ShellTreeModel.Build(null, topology, inboxUnreadCount: null, remoteCache: cache);
        Assert.True(roots.Any(root => root.Key == "group:devices"), string.Join(" | ", roots.Select(root => root.Key + ": " + root.DisplayName)));
        var devices = Assert.Single(roots.Where(r => r.Key == "group:devices"));
        var deviceNode = Assert.Single(devices.Children.Where(c => c.Key == "device:d1"));
        var projectNode = Assert.Single(deviceNode.Children.Where(c => c.NodeType == ProjectsTreeNodeType.RemoteProject));
        var threadNode = Assert.Single(projectNode.Children.Where(c => c.NodeType == ProjectsTreeNodeType.RemoteThread));

        Assert.Equal("t1", threadNode.RemoteStateId);
        Assert.Equal("Chat One", threadNode.DisplayName);
        Assert.True(threadNode.CanOpen);

        var selection = ShellTreeModel.ToSelection(threadNode);
        Assert.NotNull(selection);
        Assert.Equal("d1", selection!.RemoteDeviceId);
        Assert.Equal("t1", selection.RemoteStateId);
        Assert.Equal("Chat One", selection.RemoteStateName);
        Assert.False(selection.IsTopLevel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_local_project_read_failure_keeps_remote_chat_navigation_and_recovery_reachable(bool providerFailure)
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [], Threads = [new() { Id = "t1", Name = "Chat", ProjectId = "p1", ProjectName = "Project" }]
        });
        var roots = ShellTreeModel.Build(null, topology, remoteCache: cache, loadProjects: () =>
            throw (providerFailure ? (Exception)new ArgumentOutOfRangeException("fixture") : new IOException("Fixture store unavailable.\u001b[31m")));
        Assert.Equal(new[] { "Inbox", "Calendar", "Models", "Projects", "Devices", "Tools", "Settings" }, roots.Select(root => root.DisplayName));
        var chat = ShellTreeModel.FindNode(roots, "remote-thread:d1:t1");
        Assert.NotNull(chat); Assert.True(chat.CanOpen);
        Assert.Equal("d1", ShellTreeModel.ToSelection(chat)!.RemoteDeviceId);
        var local = ShellTreeModel.FindNode(roots, "group:projects")!;
        Assert.NotNull(ShellTreeModel.FindNode(local.Children, "page:projects"));
        var error = Assert.Single(local.Children, node => node.Key == "error:projects");
        Assert.Contains("Reload to retry", error.DisplayName);
        Assert.DoesNotContain(error.DisplayName, char.IsControl);
        var recovered = ShellTreeModel.Build(null, topology, remoteCache: cache, loadProjects: () => []);
        Assert.Null(ShellTreeModel.FindNode(recovered, "error:projects"));
        Assert.NotNull(ShellTreeModel.FindNode(recovered, "remote-thread:d1:t1"));
    }

    [Fact]
    public void Build_omits_remote_thread_children_when_cache_is_empty()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);

        using var cache = new RemoteTreeCache(null, topology);
        var roots = ShellTreeModel.Build(null, topology, inboxUnreadCount: null, remoteCache: cache);

        var devices = Assert.Single(roots.Where(r => r.Key == "group:devices"));
        var deviceNode = Assert.Single(devices.Children.Where(c => c.Key == "device:d1"));
        Assert.Empty(deviceNode.Children);
    }

    [Theory]
    [InlineData("", "/srv/peer-project")]
    [InlineData("/srv/peer-worktree", "/srv/peer-worktree")]
    public void Remote_activation_carries_the_peers_folder_without_resolving_it_on_this_machine(string threadPath, string expected)
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "peer", DeviceName = "Linux peer" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("peer", new RemoteTreeSnapshot
        {
            Projects = [new() { Id = "project", Name = "Peer project", Path = "/srv/peer-project" }],
            Threads = [new() { Id = "chat", Name = "Chat", ProjectId = "project", ProjectPath = threadPath }]
        });

        var roots = ShellTreeModel.Build(null, topology, remoteCache: cache);
        var node = Assert.Single(Flatten(roots), item => item.NodeType == ProjectsTreeNodeType.RemoteThread);
        var selection = ShellTreeModel.ToSelection(node)!;
        var input = Automaton.Cli.Services.RemoteConversationRequestFactory.CreateStreamingSend(
            selection.RemoteStateId!, "Chat", selection.RemoteWorkingDirectory!, "hello");

        Assert.Equal(expected, selection.RemoteWorkingDirectory);
        Assert.Equal(expected, input.FallbackWorkingDirectory);
    }

    [Fact]
    public void ResolveDeviceDisplayName_keeps_friendly_name_and_falls_back_to_readable_label()
    {
        // Friendly name is shown as-is.
        Assert.Equal("DESKTOP-DEMO", ShellTreeModel.ResolveDeviceDisplayName("DESKTOP-DEMO", "12345678-1234-4123-8123-123456789abc"));
        Assert.Equal("Android Device", ShellTreeModel.ResolveDeviceDisplayName("Android Device", "12345678"));

        // Blank name → readable fallback, never a bare truncated GUID.
        var blank = ShellTreeModel.ResolveDeviceDisplayName("", "12345678-1234-4123-8123-123456789abc", "Desktop");
        Assert.Contains("desktop device", blank);
        Assert.Contains("12345678", blank);
        Assert.DoesNotContain("[", blank);

        // A GUID used as a name is treated as missing too.
        var guidName = ShellTreeModel.ResolveDeviceDisplayName("12345678-1234-4123-8123-123456789abc", "12345678-1234-4123-8123-123456789abc");
        Assert.StartsWith("Device (", guidName);
    }

    [Fact]
    public void Build_uses_readable_fallback_for_device_with_blank_name()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "12345678-1234-4123-8123-123456789abc", DeviceName = "", Platform = "Desktop" }]);

        var roots = ShellTreeModel.Build(null, topology);
        var devices = Assert.Single(roots.Where(r => r.Key == "group:devices"));
        var deviceNode = Assert.Single(devices.Children.Where(c => c.Key.StartsWith("device:", StringComparison.Ordinal)));

        Assert.Contains("desktop device", deviceNode.DisplayName);
        Assert.Contains("12345678", deviceNode.DisplayName);
    }

    [Fact]
    public void Build_orders_remote_thread_children_stably_by_name()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);

        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [],
            Threads =
            [
                new RemoteTreeThreadItem { Id = "t2", Name = "Zulu chat" },
                new RemoteTreeThreadItem { Id = "t1", Name = "Alpha chat" },
            ]
        });

        var roots = ShellTreeModel.Build(null, topology, null, cache);
        var devices = Assert.Single(roots.Where(r => r.Key == "group:devices"));
        var deviceNode = Assert.Single(devices.Children.Where(c => c.Key == "device:d1"));

        var projectNode = Assert.Single(deviceNode.Children);
        Assert.Equal(["Alpha chat", "Zulu chat"], projectNode.Children.Select(c => c.DisplayName).ToList());
    }

    [Fact]
    public void Build_groups_remote_threads_under_snapshot_projects_like_desktop()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);

        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects =
            [
                new RemoteTreeProjectItem { Id = "p2", Name = "Zulu", Path = "/work/Zulu", ThreadCount = 1 },
                new RemoteTreeProjectItem { Id = "p1", Name = "Alpha", Path = "/work/Alpha", ThreadCount = 2 },
            ],
            Threads =
            [
                new RemoteTreeThreadItem { Id = "t2", Name = "Second", ProjectId = "p1", ProjectName = "Alpha", LastModifiedAt = "2026-09-01T11:00:00Z" },
                new RemoteTreeThreadItem { Id = "t1", Name = "First", ProjectId = "p1", ProjectName = "Alpha", LastModifiedAt = "2026-09-01T12:00:00Z" },
                new RemoteTreeThreadItem { Id = "t3", Name = "Other", ProjectId = "p2", ProjectName = "Zulu" },
            ]
        });

        var roots = ShellTreeModel.Build(null, topology, null, cache);
        var devices = Assert.Single(roots, root => root.Key == "group:devices");
        var device = Assert.Single(devices.Children, child => child.Key == "device:d1");

        Assert.Equal(["Alpha", "Zulu"], device.Children.Select(child => child.DisplayName).ToList());
        Assert.Equal(["First", "Second"], device.Children[0].Children.Select(child => child.DisplayName).ToList());
        Assert.All(device.Children, project => Assert.Equal(ProjectsTreeNodeType.RemoteProject, project.NodeType));
        Assert.All(device.Children.SelectMany(project => project.Children), thread => Assert.Equal(ProjectsTreeNodeType.RemoteThread, thread.NodeType));
    }

    [Fact]
    public void Build_keeps_remote_projects_that_currently_have_no_threads()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "d1", DeviceName = "Peer" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("d1", new RemoteTreeSnapshot
        {
            Projects = [new RemoteTreeProjectItem { Id = "p1", Name = "Empty project" }],
            Threads = []
        });

        var roots = ShellTreeModel.Build(null, topology, null, cache);
        var devices = Assert.Single(roots, root => root.Key == "group:devices");
        var device = Assert.Single(devices.Children, child => child.Key == "device:d1");
        var project = Assert.Single(device.Children);

        Assert.Equal("Empty project", project.DisplayName);
        Assert.Empty(project.Children);
    }

    private static IEnumerable<ProjectsTreeItem> Flatten(IEnumerable<ProjectsTreeItem> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }
}
