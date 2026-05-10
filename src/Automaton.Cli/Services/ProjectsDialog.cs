using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class ProjectsDialog
{
    private Dialog? _dialog;
    private TreeView<ProjectsTreeNode>? _treeView;
    private List<ProjectsTreeNode> _rootNodes = [];
    private Dictionary<string, ProjectsTreeNode> _nodeByKey = new(StringComparer.OrdinalIgnoreCase);

    private string? _selectedStateFilePath;
    private string? _selectedProjectId;
    private string? _selectedThreadId;
    private string? _selectedRemoteDeviceId;
    private string? _selectedRemoteDeviceName;
    private bool _selectedIsCreateNewThread;
    private bool _closed;

    public ProjectsDialog()
    {
    }

    public ProjectsDialog(RemoteSessionService remoteSessionService, DeviceTopologyService? deviceTopologyService = null) : this()
    {
        _remoteSessionService = remoteSessionService;
        _deviceTopologyService = deviceTopologyService;
    }

    private readonly RemoteSessionService? _remoteSessionService;
    private readonly DeviceTopologyService? _deviceTopologyService;

    public ProjectsDialogResult Show()
    {
        var closeButton = new Button("Close");
        closeButton.Clicked += () => TuiApplication.RequestStop();

        var terminalWidth = TuiApplication.Top?.Frame.Width ?? 80;
        var terminalHeight = TuiApplication.Top?.Frame.Height ?? 24;
        var dialogWidth = Math.Min(terminalWidth - 2, 90);
        var dialogHeight = Math.Min(terminalHeight - 2, 30);

        _dialog = new Dialog("Projects & Remote", dialogWidth, dialogHeight, closeButton)
        {
            ColorScheme = Colors.Dialog
        };

        BuildLayout();
        RefreshTree(preserveSelection: false);
        TuiApplication.Run(_dialog);

        return _closed
            ? new ProjectsDialogResult(true, _selectedProjectId, _selectedThreadId, _selectedStateFilePath, _selectedRemoteDeviceId, _selectedRemoteDeviceName, _selectedIsCreateNewThread)
            : new ProjectsDialogResult(false, null, null, null, null, null, false);
    }

    private void BuildLayout()
    {
        if (_dialog == null)
        {
            return;
        }

        var helpLabel = new Label("Use arrows to navigate. Enter opens a thread/device or toggles a branch.")
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1)
        };

        var treeBuilder = new DelegateTreeBuilder<ProjectsTreeNode>(
            node => node.Children,
            node => node.Children.Count > 0);

        _treeView = new TreeView<ProjectsTreeNode>(treeBuilder)
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1) - 2,
            Height = Dim.Fill(3),
            ColorScheme = Colors.Base,
            MultiSelect = false
        };
        _treeView.AspectGetter = node => node.DisplayName;
        _treeView.SelectionChanged += (_, args) => ApplySelection(args.NewValue);
        _treeView.ObjectActivated += args => HandleNodeActivated(args.ActivatedObject);

        var openButton = new Button("Open Selected")
        {
            X = 1,
            Y = Pos.Bottom(_treeView) + 1,
            IsDefault = false
        };
        openButton.Clicked += () => HandleNodeActivated(_treeView?.SelectedObject);

        var refreshButton = new Button("Refresh")
        {
            X = Pos.Right(openButton) + 2,
            Y = Pos.Top(openButton)
        };
        refreshButton.Clicked += () => RefreshTree(preserveSelection: true);

        _dialog.Add(helpLabel, _treeView, openButton, refreshButton);
    }

    private void RefreshTree(bool preserveSelection)
    {
        if (_treeView == null)
        {
            return;
        }

        var selectedKey = preserveSelection ? _treeView.SelectedObject?.Key : null;
        var expandedKeys = preserveSelection
            ? CaptureExpandedKeys(_rootNodes).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        BuildTreeData();

        _treeView.ClearObjects();
        _treeView.AddObjects(_rootNodes);

        if (expandedKeys.Count > 0)
        {
            foreach (var key in expandedKeys)
            {
                if (_nodeByKey.TryGetValue(key, out var node) && node.Children.Count > 0)
                {
                    _treeView.Expand(node);
                }
            }
        }
        else
        {
            ExpandDefaultNodes(_rootNodes);
        }

        if (!string.IsNullOrEmpty(selectedKey) && _nodeByKey.TryGetValue(selectedKey, out var selectedNode))
        {
            _treeView.GoTo(selectedNode);
            ApplySelection(selectedNode);
        }
        else
        {
            ClearSelectedResult();

            var defaultNode = _rootNodes.FirstOrDefault();
            if (defaultNode != null)
            {
                _treeView.GoTo(defaultNode);
                ApplySelection(defaultNode);
            }
        }

        _treeView.SetNeedsDisplay();
    }

    private void BuildTreeData()
    {
        _rootNodes = [];
        _nodeByKey = new Dictionary<string, ProjectsTreeNode>(StringComparer.OrdinalIgnoreCase);

        try
        {
            BuildProjectsRoot();
            BuildRemoteSessionsRoot();
            BuildDiscoveredDevicesRoot();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ProjectsDialog] Error building tree: {ex.Message}");
            AddRoot(new ProjectsTreeNode(
                key: "error",
                displayName: $"Error: {ex.Message}",
                nodeType: ProjectsTreeNodeType.Info));
        }

        if (_rootNodes.Count == 0)
        {
            AddRoot(new ProjectsTreeNode(
                key: "empty",
                displayName: "No projects or remote devices found",
                nodeType: ProjectsTreeNodeType.Info));
        }
    }

    private void BuildProjectsRoot()
    {
        var db = ConfigDatabase.Instance;
        var projectRows = db.GetAllProjects();
        if (projectRows.Count == 0)
        {
            return;
        }

        var projectsRoot = AddRoot(new ProjectsTreeNode(
            key: "group:projects",
            displayName: "Projects",
            nodeType: ProjectsTreeNodeType.Group,
            expandByDefault: true));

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

            var projectNode = AddChild(projectsRoot, new ProjectsTreeNode(
                key: $"project:{projectId}",
                displayName: displayName,
                nodeType: ProjectsTreeNodeType.Project,
                projectId: projectId,
                expandByDefault: true));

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

                    AddChild(projectNode, new ProjectsTreeNode(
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
                AddChild(projectNode, new ProjectsTreeNode(
                    key: $"new-thread:{projectId}",
                    displayName: "+ New Thread",
                    nodeType: ProjectsTreeNodeType.NewThread,
                    projectId: projectId,
                    canOpen: true,
                    isCreateNewThread: true));
            }
        }
    }

    private void BuildRemoteSessionsRoot()
    {
        if (_remoteSessionService == null)
        {
            return;
        }

        var sessions = _remoteSessionService.Sessions;
        if (sessions.Count == 0)
        {
            return;
        }

        var remoteRoot = AddRoot(new ProjectsTreeNode(
            key: "group:remote-sessions",
            displayName: "Remote Sessions",
            nodeType: ProjectsTreeNodeType.Group,
            expandByDefault: true));

        foreach (var session in sessions)
        {
            var displayName = GetDeviceNameFromTopology(session.RemoteDeviceId);
            if (string.IsNullOrWhiteSpace(displayName) &&
                !string.IsNullOrWhiteSpace(session.RemoteDeviceName) &&
                !string.Equals(session.RemoteDeviceName, session.RemoteDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                displayName = session.RemoteDeviceName;
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = $"[{TruncateDeviceId(session.RemoteDeviceId)}]";
            }

            AddChild(remoteRoot, new ProjectsTreeNode(
                key: $"remote-session:{session.RemoteDeviceId}",
                displayName: displayName,
                nodeType: ProjectsTreeNodeType.RemoteDevice,
                remoteDeviceId: session.RemoteDeviceId,
                remoteDeviceName: session.RemoteDeviceName,
                canOpen: true));
        }
    }

    private void BuildDiscoveredDevicesRoot()
    {
        if (_deviceTopologyService == null)
        {
            return;
        }

        var connectedDeviceIds = _remoteSessionService?.Sessions
            .Select(session => session.RemoteDeviceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var discoveredDevices = _deviceTopologyService.Devices
            .Where(device => !connectedDeviceIds.Contains(device.DeviceId))
            .ToList();

        if (discoveredDevices.Count == 0)
        {
            return;
        }

        var discoveredRoot = AddRoot(new ProjectsTreeNode(
            key: "group:discovered-devices",
            displayName: "Discovered Devices",
            nodeType: ProjectsTreeNodeType.Group,
            expandByDefault: true));

        foreach (var device in discoveredDevices)
        {
            var status = device.Status?.ToLowerInvariant() switch
            {
                "online" => "online",
                "connected" => "connected",
                _ => "offline"
            };
            var statusIndicator = status is "online" or "connected" ? "●" : "○";
            var deviceName = device.DeviceName ?? TruncateDeviceId(device.DeviceId);

            AddChild(discoveredRoot, new ProjectsTreeNode(
                key: $"device:{device.DeviceId}",
                displayName: $"{statusIndicator} {deviceName} ({status})",
                nodeType: ProjectsTreeNodeType.RemoteDevice,
                remoteDeviceId: device.DeviceId,
                remoteDeviceName: device.DeviceName,
                canOpen: true));
        }
    }

    private void HandleNodeActivated(ProjectsTreeNode? node)
    {
        if (node == null)
        {
            MessageBox.Query(40, 3, "Selection", "Please select a thread or remote device to open.", "OK");
            return;
        }

        if (node.CanOpen)
        {
            ApplySelection(node);
            _closed = true;
            TuiApplication.RequestStop();
            return;
        }

        if (_treeView != null && node.Children.Count > 0)
        {
            if (_treeView.IsExpanded(node))
            {
                _treeView.Collapse(node);
            }
            else
            {
                _treeView.Expand(node);
            }

            _treeView.SetNeedsDisplay();
            return;
        }

        MessageBox.Query(40, 3, "Selection", "Please select a thread or remote device to open.", "OK");
    }

    private void ApplySelection(ProjectsTreeNode? node)
    {
        ClearSelectedResult();

        if (node == null || !node.CanOpen)
        {
            return;
        }

        _selectedProjectId = node.ProjectId;
        _selectedThreadId = node.ThreadId;
        _selectedStateFilePath = node.StateFilePath;
        _selectedRemoteDeviceId = node.RemoteDeviceId;
        _selectedRemoteDeviceName = node.RemoteDeviceName;
        _selectedIsCreateNewThread = node.IsCreateNewThread;
    }

    private void ClearSelectedResult()
    {
        _selectedProjectId = null;
        _selectedThreadId = null;
        _selectedStateFilePath = null;
        _selectedRemoteDeviceId = null;
        _selectedRemoteDeviceName = null;
        _selectedIsCreateNewThread = false;
    }

    private void ExpandDefaultNodes(IEnumerable<ProjectsTreeNode> nodes)
    {
        if (_treeView == null)
        {
            return;
        }

        foreach (var node in nodes)
        {
            if (node.ExpandByDefault && node.Children.Count > 0)
            {
                _treeView.Expand(node);
            }

            ExpandDefaultNodes(node.Children);
        }
    }

    private IEnumerable<string> CaptureExpandedKeys(IEnumerable<ProjectsTreeNode> nodes)
    {
        if (_treeView == null)
        {
            yield break;
        }

        foreach (var node in nodes)
        {
            if (node.Children.Count > 0 && _treeView.IsExpanded(node))
            {
                yield return node.Key;
            }

            foreach (var childKey in CaptureExpandedKeys(node.Children))
            {
                yield return childKey;
            }
        }
    }

    private ProjectsTreeNode AddRoot(ProjectsTreeNode node)
    {
        _rootNodes.Add(node);
        _nodeByKey[node.Key] = node;
        return node;
    }

    private ProjectsTreeNode AddChild(ProjectsTreeNode parent, ProjectsTreeNode child)
    {
        parent.Children.Add(child);
        _nodeByKey[child.Key] = child;
        return child;
    }

    private string? GetDeviceNameFromTopology(string deviceId)
    {
        if (_deviceTopologyService == null)
        {
            return null;
        }

        var device = _deviceTopologyService.Devices.FirstOrDefault(d =>
            d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        return device?.DeviceName;
    }

    private static string TruncateDeviceId(string deviceId)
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

    private sealed class ProjectsTreeNode
    {
        public ProjectsTreeNode(
            string key,
            string displayName,
            ProjectsTreeNodeType nodeType,
            string? projectId = null,
            string? threadId = null,
            string? stateFilePath = null,
            string? remoteDeviceId = null,
            string? remoteDeviceName = null,
            bool canOpen = false,
            bool isCreateNewThread = false,
            bool expandByDefault = false)
        {
            Key = key;
            DisplayName = displayName;
            NodeType = nodeType;
            ProjectId = projectId;
            ThreadId = threadId;
            StateFilePath = stateFilePath;
            RemoteDeviceId = remoteDeviceId;
            RemoteDeviceName = remoteDeviceName;
            CanOpen = canOpen;
            IsCreateNewThread = isCreateNewThread;
            ExpandByDefault = expandByDefault;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public ProjectsTreeNodeType NodeType { get; }
        public string? ProjectId { get; }
        public string? ThreadId { get; }
        public string? StateFilePath { get; }
        public string? RemoteDeviceId { get; }
        public string? RemoteDeviceName { get; }
        public bool CanOpen { get; }
        public bool IsCreateNewThread { get; }
        public bool ExpandByDefault { get; }
        public List<ProjectsTreeNode> Children { get; } = [];
    }

    private enum ProjectsTreeNodeType
    {
        Group,
        Project,
        LocalThread,
        NewThread,
        RemoteDevice,
        Info
    }
}

public sealed record ProjectsDialogResult(bool Opened, string? ProjectId, string? ThreadId, string? StateFilePath, string? RemoteDeviceId, string? RemoteDeviceName, bool IsCreateNewThread = false);
