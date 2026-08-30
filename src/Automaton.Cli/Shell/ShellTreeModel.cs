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
        string? threadId = null,
        string? stateFilePath = null,
        string? remoteDeviceId = null,
        string? remoteDeviceName = null,
        string? remoteStateId = null,
        string? remoteStateName = null,
        bool canOpen = false,
        bool isCreateNewThread = false,
        bool expandByDefault = false,
        string? topLevelAction = null)
    {
        Key = key;
        DisplayName = displayName;
        NodeType = nodeType;
        ProjectId = projectId;
        ThreadId = threadId;
        StateFilePath = stateFilePath;
        RemoteDeviceId = remoteDeviceId;
        RemoteDeviceName = remoteDeviceName;
        RemoteStateId = remoteStateId;
        RemoteStateName = remoteStateName;
        CanOpen = canOpen;
        IsCreateNewThread = isCreateNewThread;
        ExpandByDefault = expandByDefault;
        TopLevelAction = topLevelAction;
    }

    public string Key { get; }
    public string DisplayName { get; }
    public ProjectsTreeNodeType NodeType { get; }
    public string? ProjectId { get; }
    public string? ThreadId { get; }
    public string? StateFilePath { get; }
    public string? RemoteDeviceId { get; }
    public string? RemoteDeviceName { get; }
    public string? RemoteStateId { get; }
    public string? RemoteStateName { get; }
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
    public string? ThreadId { get; init; }
    public string? StateFilePath { get; init; }
    public string? RemoteDeviceId { get; init; }
    public string? RemoteDeviceName { get; init; }
    public string? RemoteStateId { get; init; }
    public string? RemoteStateName { get; init; }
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
    public static List<ProjectsTreeItem> Build(
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        int? inboxUnreadCount = null,
        RemoteTreeCache? remoteCache = null)
    {
        var roots = new List<ProjectsTreeItem>();

        try
        {
            BuildTopLevelRoot(roots, inboxUnreadCount);
            BuildProjectsRoot(roots);
            BuildRemoteSessionsRoot(roots, remoteSessions, topology, remoteCache);
            BuildDiscoveredDevicesRoot(roots, remoteSessions, topology, remoteCache);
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
                ThreadId = node.ThreadId,
                StateFilePath = node.StateFilePath,
            },
            ProjectsTreeNodeType.RemoteDevice => new ProjectsTreeSelection
            {
                RemoteDeviceId = node.RemoteDeviceId,
                RemoteDeviceName = node.RemoteDeviceName,
            },
            ProjectsTreeNodeType.RemoteThread => new ProjectsTreeSelection
            {
                RemoteDeviceId = node.RemoteDeviceId,
                RemoteDeviceName = node.RemoteDeviceName,
                RemoteStateId = node.RemoteStateId,
                RemoteStateName = node.RemoteStateName,
            },
            ProjectsTreeNodeType.TopLevel => new ProjectsTreeSelection
            {
                TopLevelAction = node.TopLevelAction,
            },
            _ => null,
        };
    }

    /// <summary>
    /// Adds the workspace navigation leaves (Inbox, Goals, Devices, Settings).
    /// Opening one activates the matching shell page (Phase 3). Always present,
    /// independent of projects/devices. The Inbox leaf carries an unread-count
    /// badge (e.g. "Inbox (3)") when <paramref name="inboxUnreadCount"/> &gt; 0.
    /// </summary>
    internal static void BuildTopLevelRoot(List<ProjectsTreeItem> roots, int? inboxUnreadCount = null)
    {
        var workspace = new ProjectsTreeItem(
            key: "group:workspace",
            displayName: "Workspace",
            nodeType: ProjectsTreeNodeType.Group);

        var inboxLabel = inboxUnreadCount is > 0 ? $"Inbox ({inboxUnreadCount})" : "Inbox";
        workspace.Children.Add(new ProjectsTreeItem(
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

        workspace.Children.Add(new ProjectsTreeItem(
            key: "page:devices",
            displayName: "Devices",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "devices"));

        workspace.Children.Add(new ProjectsTreeItem(
            key: "page:settings",
            displayName: "Settings",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "settings"));

        workspace.Children.Add(new ProjectsTreeItem(
            key: "page:providers",
            displayName: "Providers",
            nodeType: ProjectsTreeNodeType.TopLevel,
            canOpen: true,
            topLevelAction: "providers"));

        roots.Insert(0, workspace);
    }

    private static void BuildProjectsRoot(List<ProjectsTreeItem> roots)
    {
        var db = ConfigDatabase.Instance;
        var projectRows = db.GetAllProjects();
        if (projectRows.Count == 0)
        {
            return;
        }

        var projectsRoot = new ProjectsTreeItem(
            key: "group:projects",
            displayName: "Projects",
            nodeType: ProjectsTreeNodeType.Group);
        roots.Add(projectsRoot);

        foreach (var row in projectRows)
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
                    ? Path.GetFileName(projectPath) ?? projectId[..8]
                    : projectId[..8]);

            var projectNode = new ProjectsTreeItem(
                key: $"project:{projectId}",
                displayName: displayName,
                nodeType: ProjectsTreeNodeType.Project,
                projectId: projectId);
            projectsRoot.Children.Add(projectNode);

            var threadRows = db.GetThreadsForProject(projectId);
            if (threadRows.Count > 0)
            {
                foreach (var threadRow in threadRows)
                {
                    var threadId = threadRow["Id"] as string;
                    if (string.IsNullOrWhiteSpace(threadId))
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
                        threadId: threadId,
                        stateFilePath: stateFilePath,
                        canOpen: true));
                }
            }
            else
            {
                projectNode.Children.Add(new ProjectsTreeItem(
                    key: $"new-thread:{projectId}",
                    displayName: "+ New Thread",
                    nodeType: ProjectsTreeNodeType.NewThread,
                    projectId: projectId,
                    canOpen: true,
                    isCreateNewThread: true));
            }
        }
    }

    private static void BuildRemoteSessionsRoot(
        List<ProjectsTreeItem> roots,
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        RemoteTreeCache? remoteCache = null)
    {
        if (remoteSessions == null)
        {
            return;
        }

        var sessions = remoteSessions.Sessions
            .OrderBy(session => ResolveDeviceDisplayName(
                GetDeviceNameFromTopology(topology, session.RemoteDeviceId) ?? session.RemoteDeviceName,
                session.RemoteDeviceId), StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        var remoteRoot = new ProjectsTreeItem(
            key: "group:remote-sessions",
            displayName: "Remote Sessions",
            nodeType: ProjectsTreeNodeType.Group);
        roots.Add(remoteRoot);

        foreach (var session in sessions)
        {
            var topologyName = GetDeviceNameFromTopology(topology, session.RemoteDeviceId);
            var displayName = ResolveDeviceDisplayName(
                topologyName ?? session.RemoteDeviceName,
                session.RemoteDeviceId);

            var deviceNode = new ProjectsTreeItem(
                key: $"remote-session:{session.RemoteDeviceId}",
                displayName: displayName,
                nodeType: ProjectsTreeNodeType.RemoteDevice,
                remoteDeviceId: session.RemoteDeviceId,
                remoteDeviceName: session.RemoteDeviceName,
                canOpen: true);
            AddRemoteThreadChildren(deviceNode, session.RemoteDeviceId, displayName, remoteCache);
            remoteRoot.Children.Add(deviceNode);
        }
    }

    private static void BuildDiscoveredDevicesRoot(
        List<ProjectsTreeItem> roots,
        RemoteSessionService? remoteSessions,
        DeviceTopologyService? topology,
        RemoteTreeCache? remoteCache = null)
    {
        if (topology == null)
        {
            return;
        }

        var connectedDeviceIds = remoteSessions?.Sessions
            .Select(session => session.RemoteDeviceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var discoveredDevices = topology.Devices
            .Where(device => !connectedDeviceIds.Contains(device.DeviceId))
            .ToList();

        if (discoveredDevices.Count == 0)
        {
            return;
        }

        var discoveredRoot = new ProjectsTreeItem(
            key: "group:discovered-devices",
            displayName: "Discovered Devices",
            nodeType: ProjectsTreeNodeType.Group);
        roots.Add(discoveredRoot);

        foreach (var device in discoveredDevices)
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
                remoteDeviceName: device.DeviceName,
                canOpen: true);
            AddRemoteThreadChildren(deviceNode, device.DeviceId, deviceName, remoteCache);
            discoveredRoot.Children.Add(deviceNode);
        }
    }

    /// <summary>
    /// Adds the peer's advertised chat threads (from the <see cref="RemoteTreeCache"/>)
    /// as openable children of a remote device node, so remote chats show in the tree.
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

        var threads = remoteCache.GetThreads(deviceId)
            .OrderBy(thread => thread.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (threads.Count == 0)
        {
            return;
        }

        foreach (var thread in threads)
        {
            deviceNode.Children.Add(new ProjectsTreeItem(
                key: $"remote-thread:{deviceId}:{thread.StateId}",
                displayName: thread.Name,
                nodeType: ProjectsTreeNodeType.RemoteThread,
                remoteDeviceId: deviceId,
                remoteDeviceName: deviceName,
                remoteStateId: thread.StateId,
                remoteStateName: thread.Name,
                canOpen: true));
        }
    }

    private static string? GetDeviceNameFromTopology(DeviceTopologyService? topology, string? deviceId)
    {
        if (topology == null || string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        var device = topology.Devices.FirstOrDefault(
            d => d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(device?.DeviceName) ? null : device.DeviceName;
    }

    /// <summary>
    /// Resolves a readable device label, mirroring the desktop's display rule: the
    /// advertised name is shown as-is when present, otherwise a friendly fallback
    /// ("Desktop device (12345678)") replaces the bare truncated GUID the old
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
