using System;
using System.Collections.Generic;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;

namespace Automaton.Cli.Shell;

/// <summary>
/// The persistent left-hand tree pane: local projects/threads, remote
/// sessions/devices and top-level items. Replaces the old modal projects
/// dialog (since deleted) as the primary navigation surface.
/// </summary>
internal sealed class TreePane : FrameView
{
    private readonly TreeView<ProjectsTreeItem> _tree;
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);
    private RemoteSessionService? _remoteSessions;
    private DeviceTopologyService? _topology;
    private RemoteTreeCache? _remoteCache;
    private InboxService? _inbox;
    private List<ProjectsTreeItem> _nodes = [];
    private ProjectsTreeItem? _current;
    private bool _hasBuilt;

    /// <summary>Raised when the user activates (Enter / double-click) an openable node.</summary>
    public event Action<ProjectsTreeSelection>? NodeActivated;

    public TreePane()
    {
        Title = "Projects & Remote";
        CanFocus = false;
        ColorScheme = Colors.Base;

        _tree = new TreeView<ProjectsTreeItem>(new DelegateTreeBuilder<ProjectsTreeItem>(
            node => node.Children,
            node => node.Children.Count > 0))
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
            ColorScheme = Colors.Base,
            MultiSelect = false
        };
        _tree.AspectGetter = node => node.DisplayName;
        _tree.SelectionChanged += (_, args) => OnSelectionChanged(args.NewValue);
        _tree.ObjectActivated += args => Activate(args.ActivatedObject);
        Add(_tree);
    }

    public void AttachData(RemoteSessionService? remoteSessions, DeviceTopologyService? topology, RemoteTreeCache? remoteCache = null)
    {
        _remoteSessions = remoteSessions;
        _topology = topology;
        _remoteCache = remoteCache;
        Refresh();
    }

    /// <summary>
    /// Supplies the inbox service so the Inbox leaf can carry an unread-count
    /// badge (spec §3.1: "Inbox (n)"). The count is re-queried on every
    /// <see cref="Refresh"/>, so the periodic tree-refresh tick keeps it live.
    /// </summary>
    public void AttachInbox(InboxService inbox)
    {
        _inbox = inbox;
        Refresh();
    }

    public void Refresh()
    {
        var currentKey = _current?.Key;

        // The unread count is a fast COUNT(*) query; fetch it synchronously like
        // the rest of the tree data (all DB-backed, called from the UI thread).
        int? inboxUnreadCount = null;
        if (_inbox != null)
        {
            try
            {
                inboxUnreadCount = _inbox.GetUnreadCountAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] inbox unread count failed: {ex.Message}");
            }
        }

        var newNodes = ShellTreeModel.Build(_remoteSessions, _topology, inboxUnreadCount, _remoteCache);

        // Desktop-style no-op guard (MainWindowViewModel.MenuBuilder.cs): when the
        // rebuild would produce exactly the same tree, leave the TreeView alone —
        // selection, expansion and scroll position all stay put. This is what stops
        // the tree from visibly re-arranging on every 5 s poll tick when nothing
        // actually changed.
        if (_hasBuilt && TreesEquivalent(_nodes, newNodes))
        {
            _tree.SetNeedsDisplay();
            return;
        }

        // Recapture from scratch: keeping stale keys would make a collapsed node
        // spring back open on the next refresh tick.
        _expandedKeys.Clear();
        CaptureExpandedKeys(_nodes);

        _nodes = newNodes;
        _tree.ClearObjects();
        _tree.AddObjects(_nodes);

        // Only apply the default expansion on the very first build. After that the
        // captured set is authoritative, including when it is empty because the
        // user collapsed everything.
        if (!_hasBuilt)
        {
            ExpandDefaultNodes(_nodes);
            _hasBuilt = true;
        }
        else
        {
            foreach (var key in _expandedKeys)
            {
                if (ShellTreeModel.FindNode(_nodes, key) is { Children.Count: > 0 } node)
                {
                    _tree.Expand(node);
                }
            }
        }

        if (currentKey != null && ShellTreeModel.FindNode(_nodes, currentKey) is { } match)
        {
            _tree.GoTo(match);
            _current = match;
        }
        else
        {
            _current = null;
            if (_nodes.Count > 0)
            {
                _tree.GoTo(_nodes[0]);
                _current = _nodes[0];
            }
        }

        _tree.SetNeedsDisplay();
    }

    /// <summary>
    /// Moves the tree selection to the currently active thread (called after
    /// startup load or a thread/session switch).
    /// </summary>
    public void SetCurrent(ProjectsTreeSelection? selection)
    {
        if (selection == null)
        {
            return;
        }

        var match = selection.IsCreateNewThread
            ? ShellTreeModel.FindNewThreadForProject(_nodes, selection.ProjectId ?? string.Empty)
            : ShellTreeModel.FindByThread(_nodes, selection.ThreadId ?? string.Empty);

        if (match != null)
        {
            _current = match;
            _tree.GoTo(match);
            _tree.SetNeedsDisplay();
        }
    }

    public void FocusTree()
    {
        _tree.SetFocus();
    }

    public bool IsFocused()
    {
        return _tree.HasFocus;
    }

    public override bool OnKeyDown(KeyEvent e)
    {
        // Key.R / Key.N are the shifted letters; match the lowercase forms too.
        switch (e.Key)
        {
            case Key.R:
            case (Key)'r':
                Refresh();
                return true;

            case Key.N:
            case (Key)'n':
                var newThreadSelection = GetNewThreadSelection();
                if (newThreadSelection != null)
                {
                    NodeActivated?.Invoke(newThreadSelection);
                    return true;
                }
                break;

            case Key.Enter:
                // Fallback in case the TreeView did not surface activation itself.
                if (_tree.SelectedObject is { CanOpen: true } selected)
                {
                    Activate(selected);
                    return true;
                }
                break;
        }

        return base.OnKeyDown(e);
    }

    private void OnSelectionChanged(ProjectsTreeItem? node)
    {
        _current = node;

        if (node is { NodeType: ProjectsTreeNodeType.Project or ProjectsTreeNodeType.Group, ExpandByDefault: true, Children.Count: > 0 } &&
            !_tree.IsExpanded(node))
        {
            _tree.Expand(node);
        }
    }

    private void Activate(ProjectsTreeItem? node)
    {
        if (node == null)
        {
            return;
        }

        if (node.IsCreateNewThread)
        {
            NodeActivated?.Invoke(new ProjectsTreeSelection
            {
                IsCreateNewThread = true,
                ProjectId = node.ProjectId,
                ProjectName = node.ProjectName,
            });
            return;
        }

        if (!node.CanOpen)
        {
            // Toggle expand/collapse for branch nodes.
            if (node.Children.Count > 0)
            {
                if (_tree.IsExpanded(node))
                {
                    _tree.Collapse(node);
                }
                else
                {
                    _tree.Expand(node);
                }

                _tree.SetNeedsDisplay();
            }

            return;
        }

        var selection = ShellTreeModel.ToSelection(node);
        if (selection != null)
        {
            NodeActivated?.Invoke(selection);
        }
    }

    private ProjectsTreeSelection? GetNewThreadSelection()
    {
        var selected = _tree.SelectedObject ?? _current;
        if (selected == null)
        {
            return null;
        }

        if (selected.IsCreateNewThread)
        {
            return new ProjectsTreeSelection
            {
                IsCreateNewThread = true,
                ProjectId = selected.ProjectId,
                ProjectName = selected.ProjectName,
            };
        }

        if (selected.NodeType == ProjectsTreeNodeType.Project)
        {
            return new ProjectsTreeSelection
            {
                IsCreateNewThread = true,
                ProjectId = selected.ProjectId,
                ProjectName = selected.ProjectName,
            };
        }

        // Walk up to the enclosing project via the known key scheme.
        if (selected.NodeType == ProjectsTreeNodeType.LocalThread)
        {
            return new ProjectsTreeSelection
            {
                IsCreateNewThread = true,
                ProjectId = selected.ProjectId,
                ProjectName = selected.ProjectName,
            };
        }

        return null;
    }

    private void CaptureExpandedKeys(IEnumerable<ProjectsTreeItem> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Children.Count > 0 && _tree.IsExpanded(node))
            {
                _expandedKeys.Add(node.Key);
            }

            CaptureExpandedKeys(node.Children);
        }
    }

    /// <summary>True when two trees are structurally identical (keys + labels + shape).</summary>
    private static bool TreesEquivalent(List<ProjectsTreeItem> a, List<ProjectsTreeItem> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!NodeEquivalent(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool NodeEquivalent(ProjectsTreeItem a, ProjectsTreeItem b)
    {
        return string.Equals(a.Key, b.Key, StringComparison.Ordinal) &&
               string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) &&
               TreesEquivalent(a.Children, b.Children);
    }

    private void ExpandDefaultNodes(IEnumerable<ProjectsTreeItem> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.ExpandByDefault && node.Children.Count > 0)
            {
                _tree.Expand(node);
            }

            ExpandDefaultNodes(node.Children);
        }
    }
}
