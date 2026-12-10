using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Services;

namespace Automaton.Cli.Shell;

/// <summary>
/// Node categories in the persistent shell tree.
/// </summary>
internal enum ProjectsTreeNodeType
{
    Group,
    Project,
    LocalThread,
    NewThread,
    RemoteDevice,
    RemoteProject,
    RemoteThread,
    Info,
    TopLevel,
}

/// <summary>
/// A node in the persistent shell tree (left pane). Local threads and remote
/// device sessions are represented by the same record so TreeView and
/// selection handling can treat them uniformly.
/// </summary>
internal sealed class ProjectsTreeItem
{
    public ProjectsTreeItem(
        string key,
        string displayName,
        ProjectsTreeNodeType nodeType,
        string? projectId = null,
        string? projectName = null,
        string? threadId = null,
        string? threadName = null,
        string? stateFilePath = null,
        string? remoteDeviceId = null,
        string? remoteDeviceName = null,
        string? remoteStateId = null,
        string? remoteStateName = null,
        bool canOpen = false,
        bool isCreateNewThread = false,
        bool expandByDefault = false,
        string? topLevelAction = null,
        string? remoteWorkingDirectory = null)
    {
        Key = key;
        DisplayName = displayName;
        NodeType = nodeType;
        ProjectId = projectId;
        ProjectName = projectName;
        ThreadId = threadId;
        ThreadName = threadName;
        StateFilePath = stateFilePath;
        RemoteDeviceId = remoteDeviceId;
        RemoteDeviceName = remoteDeviceName;
        RemoteStateId = remoteStateId;
        RemoteStateName = remoteStateName;
        CanOpen = canOpen;
        IsCreateNewThread = isCreateNewThread;
        ExpandByDefault = expandByDefault;
        TopLevelAction = topLevelAction;
        RemoteWorkingDirectory = remoteWorkingDirectory;
    }

    public string Key { get; }
    public string DisplayName { get; }
    public ProjectsTreeNodeType NodeType { get; }
    public string? ProjectId { get; }
    public string? ProjectName { get; }
    public string? ThreadId { get; }
    public string? ThreadName { get; }
    public string? StateFilePath { get; }
    public string? RemoteDeviceId { get; }
    public string? RemoteDeviceName { get; }
    public string? RemoteStateId { get; }
    public string? RemoteStateName { get; }
    public string? RemoteWorkingDirectory { get; }
    public bool CanOpen { get; }
    public bool IsCreateNewThread { get; }
    public bool ExpandByDefault { get; }

    /// <summary>
    /// For <see cref="ProjectsTreeNodeType.TopLevel"/> leaves: the page the
    /// shell should activate when the node is opened (e.g. "Inbox").
    /// </summary>
    public string? TopLevelAction { get; }

    public List<ProjectsTreeItem> Children { get; } = [];
}

/// <summary>
/// The result of a tree activation: which thread/device the shell should
/// switch to, or which top-level page to open.
/// </summary>
internal sealed record ProjectsTreeSelection
{
    public string? ProjectId { get; init; }
    public string? ProjectName { get; init; }
    public string? ThreadId { get; init; }
    public string? ThreadName { get; init; }
    public string? StateFilePath { get; init; }
    public string? RemoteDeviceId { get; init; }
    public string? RemoteDeviceName { get; init; }
    public string? RemoteStateId { get; init; }
    public string? RemoteStateName { get; init; }
    public string? RemoteWorkingDirectory { get; init; }
    public bool IsCreateNewThread { get; init; }
    public string? TopLevelAction { get; init; }

    public bool IsTopLevel => !IsCreateNewThread && TopLevelAction is not null &&
        ThreadId is null && RemoteDeviceId is null && RemoteStateId is null;
}

/// <summary>
/// Builds the persistent shell tree from the same data the Projects dialog
/// used (ConfigDatabase + remote session/topology services). Shared by the
/// left tree pane and (until the dialog is retired) the modal projects dialog.
/// </summary>
internal static class ShellTreeModel
{
    internal static List<ProjectsTreeItem> Filter(IEnumerable<ProjectsTreeItem> nodes, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return nodes.ToList();
        var result = new List<ProjectsTreeItem>();
        foreach (var node in nodes)
        {
            var matches = node.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
            var children = matches ? node.Children.ToList() : Filter(node.Children, query);
            if (!matches && children.Count == 0) continue;
            var copy = new ProjectsTreeItem(node.Key, node.DisplayName, node.NodeType,
                node.ProjectId, node.ProjectName, node.ThreadId, node.ThreadName, node.StateFilePath,
                node.RemoteDeviceId, node.RemoteDeviceName, node.RemoteStateId, node.RemoteStateName,
                node.CanOpen, node.IsCreateNewThread, node.ExpandByDefault, node.TopLevelAction, node.RemoteWorkingDirectory);
            copy.Children.AddRange(children); result.Add(copy);
        }
        return result;
    }

    internal static ProjectsTreeItem? FindSelection(IEnumerable<ProjectsTreeItem> nodes, ProjectsTreeSelection selection)
    {
        foreach (var node in nodes)
        {
            var matches = !string.IsNullOrEmpty(selection.RemoteDeviceId)
                ? node.RemoteDeviceId == selection.RemoteDeviceId &&
                  (string.IsNullOrEmpty(selection.RemoteStateId)
                    ? node.NodeType == ProjectsTreeNodeType.RemoteDevice
                    : node.NodeType == ProjectsTreeNodeType.RemoteThread && node.RemoteStateId == selection.RemoteStateId)
                : node.NodeType == ProjectsTreeNodeType.LocalThread && node.ThreadId == selection.ThreadId && !string.IsNullOrEmpty(selection.ThreadId);
            if (matches) return node;
            if (FindSelection(node.Children, selection) is { } child) return child;
        }
        return null;
    }
    public static List<ProjectsTreeItem> Build(
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        int? inboxUnreadCount = null,
        RemoteTreeCache? remoteCache = null,
        Func<List<Dictionary<string, object?>>>? loadProjects = null,
        string? selectedPeerId = null)
    {
        var roots = new List<ProjectsTreeItem>();

        try
        {
            if (selectedPeerId != null)
            {
                roots.Add(new ProjectsTreeItem("info:peer-only", "Local chats: automaton chat", ProjectsTreeNodeType.Info));
                BuildDevicesRoot(roots, remoteSessions, topology, remoteCache, selectedPeerId);
                roots.Add(new ProjectsTreeItem("page:settings", "Settings", ProjectsTreeNodeType.TopLevel,
                    canOpen: true, topLevelAction: "settings"));
                return roots;
            }
            BuildTopLevelRoot(roots, inboxUnreadCount);
            try { BuildProjectsRoot(roots, loadProjects); }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ShellTreeModel] Local project load failed: {ex.GetType().Name}: {ex.Message}");
                var message = string.Concat(ex.Message.Take(256).Select(character => char.IsControl(character) ? ' ' : character));
                roots.Single(root => root.Key == "group:projects").Children.Add(new ProjectsTreeItem(
                    "error:projects", $"Could not load local projects: {message} Reload to retry.", ProjectsTreeNodeType.Info));
            }
            BuildDevicesRoot(roots, remoteSessions, topology, remoteCache);
            OrderRoots(roots);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ShellTreeModel] Error building tree: {ex.Message}");
            roots.Add(new ProjectsTreeItem(
                key: "error",
                displayName: $"Error: {ex.Message}",
                nodeType: ProjectsTreeNodeType.Info));
        }

        if (roots.Count == 0)
        {
            roots.Add(new ProjectsTreeItem(
                key: "empty",
                displayName: "No projects or remote devices found",
                nodeType: ProjectsTreeNodeType.Info));
        }

        return roots;
    }

    /// <summary>Finds a node by key (case-insensitive).</summary>
    public static ProjectsTreeItem? FindNode(List<ProjectsTreeItem> nodes, string key)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var match = FindNode(node.Children, key);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>Finds a local thread node by thread id (case-insensitive).</summary>
    public static ProjectsTreeItem? FindByThread(List<ProjectsTreeItem> nodes, string threadId)
    {
        foreach (var node in nodes)
        {
            if (node.NodeType == ProjectsTreeNodeType.LocalThread &&
                string.Equals(node.ThreadId, threadId, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var match = FindByThread(node.Children, threadId);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>Finds the "+ New Thread" child of a project (if present).</summary>
    public static ProjectsTreeItem? FindNewThreadForProject(List<ProjectsTreeItem> nodes, string projectId)
    {
        foreach (var node in nodes)
        {
            if (node.IsCreateNewThread &&
                string.Equals(node.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var match = FindNewThreadForProject(node.Children, projectId);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// Converts an openable node into a selection, or null when the node
    /// cannot be opened (groups, branch nodes, info leaves).
    /// </summary>
    public static ProjectsTreeSelection? ToSelection(ProjectsTreeItem? node)
    {
        if (node is null || !node.CanOpen || node.IsCreateNewThread)
        {
            return null;
        }

        return node.NodeType switch
        {
            ProjectsTreeNodeType.LocalThread => new ProjectsTreeSelection
            {
                ProjectId = node.ProjectId,
                ProjectName = node.ProjectName,
                ThreadId = node.ThreadId,
                ThreadName = node.ThreadName,
                StateFilePath = node.StateFilePath,
            },
            ProjectsTreeNodeType.RemoteDevice => new ProjectsTreeSelection
            {
                RemoteDeviceId = node.RemoteDeviceId,
                RemoteDeviceName = node.RemoteDeviceName,
            },
            ProjectsTreeNodeType.RemoteThread => new ProjectsTreeSelection
            {
                ProjectId = node.ProjectId,
                ProjectName = node.ProjectName,
                RemoteDeviceId = node.RemoteDeviceId,
                RemoteDeviceName = node.RemoteDeviceName,
                RemoteStateId = node.RemoteStateId,
                RemoteStateName = node.RemoteStateName,
                RemoteWorkingDirectory = node.RemoteWorkingDirectory,
            },
            ProjectsTreeNodeType.TopLevel => new ProjectsTreeSelection
            {
                ProjectId = node.ProjectId,
                ProjectName = node.ProjectName,
                TopLevelAction = node.TopLevelAction,
            },
            _ => null,
        };
    }

    /// <summary>
    /// Adds the workspace navigation leaves (Inbox, Goals, Calendar, Models, Settings).
    /// Opening one activates the matching shell page (Phase 3). Always present,
    /// independent of projects/devices. The Inbox leaf carries an unread-count
    /// badge (e.g. "Inbox (3)") when <paramref name="inboxUnreadCount"/> &gt; 0.
    /// </summary>
    internal static void BuildTopLevelRoot(List<ProjectsTreeItem> roots, int? inboxUnreadCount = null)
    {
        var workspace = new ProjectsTreeItem(
            key: "group:tools",
            displayName: "Tools",
            nodeType: ProjectsTreeNodeType.Group);

        workspace.Children.Add(new ProjectsTreeItem("page:chats", "Chats", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "chats"));
        workspace.Children.Add(new ProjectsTreeItem("page:search", "Search chats", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "search"));
        workspace.Children.Add(new ProjectsTreeItem("page:mcp", "Local MCP servers", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "mcp"));
        workspace.Children.Add(new ProjectsTreeItem("page:capabilities", "Tools and diagnostics", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "capabilities"));
        workspace.Children.Add(new ProjectsTreeItem("page:review", "Review changes", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "review"));

        var inboxLabel = inboxUnreadCount is > 0 ? $"Inbox ({inboxUnreadCount})" : "Inbox";
        roots.Add(new ProjectsTreeItem(
            key: "page:inbox",
            displayName: inboxLabel,
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "inbox"));

        workspace.Children.Add(new ProjectsTreeItem(
            key: "page:goals",
            displayName: "Goals",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "goals"));

        roots.Add(new ProjectsTreeItem(
            key: "page:calendar",
            displayName: "Calendar",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "calendar"));

        roots.Add(new ProjectsTreeItem(
            key: "page:models",
            displayName: "Models",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "models"));

        roots.Add(new ProjectsTreeItem(
            key: "page:settings",
            displayName: "Settings",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "settings"));

        roots.Add(workspace);
    }

    // Preserve the order of the desktop's supported primary destinations. CLI-only
    // management pages live under Tools rather than duplicating Projects/Devices.
    internal static void OrderRoots(List<ProjectsTreeItem> roots)
    {
        string[] order = ["page:inbox", "page:calendar", "page:models", "group:projects", "group:devices", "group:tools", "page:settings"];
        roots.Sort((left, right) => Rank(left.Key).CompareTo(Rank(right.Key)));
        int Rank(string key) { var index = Array.IndexOf(order, key); return index < 0 ? order.Length : index; }
    }

    private static void BuildProjectsRoot(List<ProjectsTreeItem> roots, Func<List<Dictionary<string, object?>>>? loadProjects = null)
    {
        var projectsRoot = new ProjectsTreeItem(
            key: "group:projects",
            displayName: "Projects",
            nodeType: ProjectsTreeNodeType.Group,
            expandByDefault: true);
        roots.Add(projectsRoot);

        projectsRoot.Children.Add(new ProjectsTreeItem("page:projects", "Manage projects", ProjectsTreeNodeType.TopLevel,
            canOpen: true, topLevelAction: "projects"));

        var db = ConfigDatabase.Instance;
        var projectRows = loadProjects == null ? db.GetAllProjects() : loadProjects();

        foreach (var row in projectRows
            .OrderBy(row => row["Name"] as string ?? row["Path"] as string ?? row["Id"] as string,
                StringComparer.OrdinalIgnoreCase))
        {
            var projectId = row["Id"] as string;
            var projectName = row["Name"] as string;
            var projectPath = row["Path"] as string;

            // Skip projects without a valid ID
            if (string.IsNullOrWhiteSpace(projectId))
            {
                continue;
            }

            // Use fallback name from path if name is empty, similar to Desktop UI
            var displayName = !string.IsNullOrWhiteSpace(projectName)
                ? projectName
                : (!string.IsNullOrWhiteSpace(projectPath)
                    ? Path.GetFileName(projectPath) ?? projectId[..Math.Min(8, projectId.Length)]
                    : projectId[..Math.Min(8, projectId.Length)]);

            var projectNode = new ProjectsTreeItem(
                key: $"project:{projectId}",
                displayName: displayName,
                nodeType: ProjectsTreeNodeType.Project,
                projectId: projectId,
                projectName: displayName);
            projectsRoot.Children.Add(projectNode);
            projectNode.Children.Add(new ProjectsTreeItem($"project-goals:{projectId}", "Goals", ProjectsTreeNodeType.TopLevel,
                projectId: projectId, projectName: displayName, canOpen: true, topLevelAction: "goals"));

            var threadRows = db.GetThreadsForProject(projectId);
            if (threadRows.Count > 0)
            {
                // The database supplies desktop's most-recently-modified chat order.
                foreach (var threadRow in threadRows)
                {
                    var threadId = threadRow["Id"] as string;
                    if (string.IsNullOrWhiteSpace(threadId))
                    {
                        continue;
                    }

                    // Archived chats keep their row but leave the tree until restored.
                    if (ConfigDatabase.IsThreadRowArchived(threadRow))
                    {
                        continue;
                    }

                    var threadName = threadRow["Name"] as string ?? "New Chat";
                    var stateFilePath = threadRow["StateFilePath"] as string ?? string.Empty;

                    projectNode.Children.Add(new ProjectsTreeItem(
                        key: $"thread:{threadId}",
                        displayName: threadName,
                        nodeType: ProjectsTreeNodeType.LocalThread,
                        projectId: projectId,
                        projectName: displayName,
                        threadId: threadId,
                        threadName: threadName,
                        stateFilePath: stateFilePath,
                        canOpen: true));
                }
            }

            projectNode.Children.Add(new ProjectsTreeItem(
                key: $"new-thread:{projectId}",
                displayName: "+ New Chat",
                nodeType: ProjectsTreeNodeType.NewThread,
                projectId: projectId,
                projectName: displayName,
                canOpen: true,
                isCreateNewThread: true));
        }
    }

    private sealed class DeviceTreeEntry
    {
        public required string DeviceId { get; init; }
        public string DeviceName { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public string Status { get; set; } = "offline";
    }

    /// <summary>
    /// Builds one desktop-style Devices branch. Topology and 1:1 session records are
    /// merged by device id; transport/session concepts are not exposed as separate
    /// top-level groups. The Overview leaf opens the actionable Devices page.
    /// </summary>
    private static void BuildDevicesRoot(
        List<ProjectsTreeItem> roots,
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        RemoteTreeCache? remoteCache = null,
        string? selectedPeerId = null)
    {
        var devicesRoot = new ProjectsTreeItem(
            key: "group:devices",
            displayName: "Devices",
            nodeType: ProjectsTreeNodeType.Group,
            expandByDefault: true);
        if (selectedPeerId == null) devicesRoot.Children.Add(new ProjectsTreeItem(
            key: "page:devices",
            displayName: "Overview / Connect",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "devices"));
        roots.Add(devicesRoot);

        var devices = new Dictionary<string, DeviceTreeEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in topology?.Devices ?? [])
        {
            if (string.IsNullOrWhiteSpace(device.DeviceId))
            {
                continue;
            }

            devices[device.DeviceId] = new DeviceTreeEntry
            {
                DeviceId = device.DeviceId,
                DeviceName = device.DeviceName,
                Platform = device.Platform,
                Status = device.Status,
            };
        }

        foreach (var session in remoteSessions?.Sessions ?? [])
        {
            if (string.IsNullOrWhiteSpace(session.RemoteDeviceId))
            {
                continue;
            }

            if (!devices.TryGetValue(session.RemoteDeviceId, out var entry))
            {
                entry = new DeviceTreeEntry { DeviceId = session.RemoteDeviceId };
                devices[session.RemoteDeviceId] = entry;
            }

            if (string.IsNullOrWhiteSpace(entry.DeviceName))
            {
                entry.DeviceName = session.RemoteDeviceName;
            }

            entry.Status = "connected";
        }

        var localDeviceId = remoteSessions?.LocalDeviceId;
        foreach (var device in devices.Values
            .Where(device => !string.Equals(device.DeviceId, localDeviceId, StringComparison.OrdinalIgnoreCase))
            .Where(device => selectedPeerId == null || string.Equals(device.DeviceId, selectedPeerId, StringComparison.Ordinal))
            .OrderBy(device => ResolveDeviceDisplayName(device.DeviceName, device.DeviceId, device.Platform),
                StringComparer.OrdinalIgnoreCase))
        {
            var status = device.Status?.ToLowerInvariant() switch
            {
                "online" => "online",
                "connected" => "connected",
                _ => "offline"
            };
            var statusIndicator = status is "online" or "connected" ? "●" : "○";
            var deviceName = ResolveDeviceDisplayName(device.DeviceName, device.DeviceId, device.Platform);

            var deviceNode = new ProjectsTreeItem(
                key: $"device:{device.DeviceId}",
                displayName: $"{statusIndicator} {deviceName} ({status})",
                nodeType: ProjectsTreeNodeType.RemoteDevice,
                remoteDeviceId: device.DeviceId,
                remoteDeviceName: deviceName);
            AddRemoteThreadChildren(deviceNode, device.DeviceId, deviceName, remoteCache);
            devicesRoot.Children.Add(deviceNode);
        }
    }

    /// <summary>
    /// Adds the peer's advertised project/chat hierarchy, matching Desktop's
    /// device -> project -> chat model. Older snapshots without project records
    /// are grouped from the project fields carried by each thread.
    /// </summary>
    private static void AddRemoteThreadChildren(
        ProjectsTreeItem deviceNode,
        string deviceId,
        string deviceName,
        RemoteTreeCache? remoteCache)
    {
        if (remoteCache == null)
        {
            return;
        }

        var view = remoteCache.GetView(deviceId);
        var threads = view.Threads;
        var projects = view.Projects.ToList();
        if (view.Notice != null) deviceNode.Children.Add(new ProjectsTreeItem($"remote-tree-notice:{deviceId}", view.Notice, ProjectsTreeNodeType.Info));
        if (threads.Count == 0 && projects.Count == 0)
        {
            return;
        }

        // Some peers advertise project metadata only for part of their tree.
        // Preserve chats whose project is absent, including unassigned chats.
        var knownProjects = projects.Select(project => project.ProjectId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in threads.GroupBy(thread => string.IsNullOrWhiteSpace(thread.ProjectId) ? "__unassigned__" : thread.ProjectId, StringComparer.OrdinalIgnoreCase))
        {
            if (knownProjects.Add(group.Key)) projects.Add(new RemoteProjectInfo(
                    group.Key,
                    ResolveRemoteProjectName(group.First().ProjectName, group.First().ProjectPath, group.Key),
                    group.First().ProjectPath,
                    group.Count()));
        }

        var byProject = threads.ToLookup(thread => string.IsNullOrWhiteSpace(thread.ProjectId) ? "__unassigned__" : thread.ProjectId, StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects.OrderBy(project =>
                     ResolveRemoteProjectName(project.Name, project.Path, project.ProjectId),
                     StringComparer.OrdinalIgnoreCase))
        {
            var projectName = ResolveRemoteProjectName(project.Name, project.Path, project.ProjectId);
            var projectNode = new ProjectsTreeItem(
                key: $"remote-project:{deviceId}:{project.ProjectId}",
                displayName: projectName,
                nodeType: ProjectsTreeNodeType.RemoteProject,
                projectId: project.ProjectId,
                projectName: projectName,
                remoteDeviceId: deviceId,
                remoteDeviceName: deviceName);

            foreach (var thread in byProject[project.ProjectId]
                         .OrderByDescending(thread => thread.LastModifiedAt, StringComparer.Ordinal)
                         .ThenBy(thread => thread.Name, StringComparer.OrdinalIgnoreCase))
            {
                var label = thread.AutomationEnabled ? $"{thread.Name} [auto]" : thread.Name;
                projectNode.Children.Add(new ProjectsTreeItem(
                    key: $"remote-thread:{deviceId}:{thread.StateId}",
                    displayName: label,
                    nodeType: ProjectsTreeNodeType.RemoteThread,
                    projectId: project.ProjectId,
                    projectName: projectName,
                    remoteDeviceId: deviceId,
                    remoteDeviceName: deviceName,
                    remoteStateId: thread.StateId,
                    remoteStateName: thread.Name,
                    remoteWorkingDirectory: string.IsNullOrWhiteSpace(thread.ProjectPath) ? project.Path : thread.ProjectPath,
                    canOpen: true));
            }

            deviceNode.Children.Add(projectNode);
        }
    }

    private static string ResolveRemoteProjectName(string? name, string? path, string? projectId)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            var pathName = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(pathName))
            {
                return pathName;
            }
        }

        return string.IsNullOrWhiteSpace(projectId) || projectId == "__unassigned__"
            ? "Unassigned"
            : $"Project {projectId[..Math.Min(8, projectId.Length)]}";
    }

    /// <summary>
    /// Resolves a readable device label, mirroring the desktop's display rule: the
    /// advertised name is shown as-is when present, otherwise a friendly fallback
    /// ("Desktop device (3fb68ce0)") replaces the bare truncated GUID the old
    /// fallback produced.
    /// </summary>
    public static string ResolveDeviceDisplayName(string? deviceName, string? deviceId, string? platform = null)
    {
        if (!string.IsNullOrWhiteSpace(deviceName) && !LooksLikeRawDeviceId(deviceName))
        {
            return deviceName.Trim();
        }

        var shortId = TruncateDeviceId(deviceId);
        var platformLabel = string.IsNullOrWhiteSpace(platform)
            ? string.Empty
            : platform.Trim().ToLowerInvariant();

        return string.IsNullOrEmpty(platformLabel)
            ? $"Device ({shortId})"
            : $"{platformLabel} device ({shortId})";
    }

    /// <summary>True when a "name" is really a raw device id (GUID / hex), which should not be shown as a label.</summary>
    private static bool LooksLikeRawDeviceId(string value)
    {
        var trimmed = value.Trim();
        return Guid.TryParse(trimmed, out _) ||
               (trimmed.Length == 32 && trimmed.All(Uri.IsHexDigit));
    }

    private static string TruncateDeviceId(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || deviceId.Length < 8)
        {
            return deviceId ?? "Unknown";
        }

        var firstDash = deviceId.IndexOf('-');
        if (firstDash > 0 && firstDash <= 12)
        {
            return deviceId[..firstDash];
        }

        return deviceId[..8];
    }
}
