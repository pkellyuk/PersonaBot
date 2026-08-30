using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Cli.Shell;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class ProjectsDialog
{
    private Dialog? _dialog;
    private TreeView<ProjectsTreeItem>? _treeView;
    private List<ProjectsTreeItem> _rootNodes = [];
    private Dictionary<string, ProjectsTreeItem> _nodeByKey = new(StringComparer.OrdinalIgnoreCase);

    private string? _selectedStateFilePath;
    private string? _selectedProjectId;
    private string? _selectedThreadId;
    private string? _selectedRemoteDeviceId;
    private string? _selectedRemoteDeviceName;
    private bool _selectedIsCreateNewThread;
    private bool _closed;

    private readonly RemoteSessionService? _remoteSessionService;
    private readonly DeviceTopologyService? _deviceTopologyService;

    public ProjectsDialog()
    {
    }

    public ProjectsDialog(RemoteSessionService remoteSessionService, DeviceTopologyService? deviceTopologyService = null) : this()
    {
        _remoteSessionService = remoteSessionService;
        _deviceTopologyService = deviceTopologyService;
    }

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

        var treeBuilder = new DelegateTreeBuilder<ProjectsTreeItem>(
            node => node.Children,
            node => node.Children.Count > 0);

        _treeView = new TreeView<ProjectsTreeItem>(treeBuilder)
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
        _nodeByKey = new Dictionary<string, ProjectsTreeItem>(StringComparer.OrdinalIgnoreCase);
        _rootNodes = ShellTreeModel.Build(_remoteSessionService, _deviceTopologyService);

        foreach (var node in _rootNodes)
        {
            IndexNode(node);
        }
    }

    private void IndexNode(ProjectsTreeItem node)
    {
        _nodeByKey[node.Key] = node;
        foreach (var child in node.Children)
        {
            IndexNode(child);
        }
    }

    private void HandleNodeActivated(ProjectsTreeItem? node)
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

    private void ApplySelection(ProjectsTreeItem? node)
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

    private void ExpandDefaultNodes(IEnumerable<ProjectsTreeItem> nodes)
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

    private IEnumerable<string> CaptureExpandedKeys(IEnumerable<ProjectsTreeItem> nodes)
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
}

public sealed record ProjectsDialogResult(bool Opened, string? ProjectId, string? ThreadId, string? StateFilePath, string? RemoteDeviceId, string? RemoteDeviceName, bool IsCreateNewThread = false);
