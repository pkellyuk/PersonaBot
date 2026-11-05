using Automaton.Cli.Widgets;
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
internal sealed partial class TreePane : FrameView
{
    private readonly TreeView<ProjectsTreeItem> _tree;
    private readonly TextField _search;
    private readonly Button _actionsButton;
    private ShellActionMenu? _actionsMenu;
    private bool _filtering;
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);
    private RemoteSessionService? _remoteSessions;
    private DeviceTopologyService? _topology;
    private RemoteTreeCache? _remoteCache;
    private InboxService? _inbox;
    private List<ProjectsTreeItem> _nodes = [];
    private List<ProjectsTreeItem> _visibleNodes = [];
    private ProjectsTreeItem? _current;
    private bool _hasBuilt;
    private string? _selectedPeerId;

    /// <summary>Raised when the user activates (Enter / double-click) an openable node.</summary>
    public event Action<ProjectsTreeSelection>? NodeActivated;

    public TreePane(string? selectedPeerId = null)
    {
        _selectedPeerId = selectedPeerId;
        Title = selectedPeerId == null ? "Projects & Remote" : "Peer-only chats";
        CanFocus = false;
        ColorScheme = Colors.Base;

        _search = new CliTextField("") { X = 6, Y = 0, Width = Dim.Fill(1), Height = 1, ColorScheme = Colors.Base };
        var searchLabel = new SearchFocusLabel(_search) { X = 0, Y = 0, Width = 5, Height = 1 };
        _search.Enter += _ => searchLabel.SetNeedsDisplay();
        _search.Leave += _ => searchLabel.SetNeedsDisplay();
        _search.TextChanged += _ => ApplyFilter();
        _search.KeyPress += args =>
        {
            if (args.KeyEvent.Key == Key.Enter) { _tree?.SetFocus(); args.Handled = true; }
            else if (args.KeyEvent.Key == Key.Esc) { _search.Text = ""; _tree?.SetFocus(); args.Handled = true; }
        };

        _tree = new TreeView<ProjectsTreeItem>(new DelegateTreeBuilder<ProjectsTreeItem>(
            node => node.Children,
            node => node.Children.Count > 0))
        {
            X = 0,
            Y = 3,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
            ColorScheme = Colors.Base,
            MultiSelect = false
        };
        _tree.AspectGetter = node => node.DisplayName;
        _tree.SelectionChanged += (_, args) => OnSelectionChanged(args.NewValue);
        _tree.ObjectActivated += args => Activate(args.ActivatedObject);
        _actionsButton = new Button("More") { X = 0, Y = 1, ColorScheme = Colors.Menu };
        var refresh = new Button("Reload") { X = Pos.Right(_actionsButton), Y = 1 };
        _actionsButton.Clicked += ShowActions;
        refresh.Clicked += () => { if (CanShowActions?.Invoke() != false) Refresh(); };
        Add(searchLabel, _search, _actionsButton, refresh, _tree);
    }

    // gui.cs fills TextField with its focus colour even when unfocused. Give
    // keyboard users an explicit indicator tied to this field's actual focus.
    private sealed class SearchFocusLabel(View input) : Label("Find:")
    {
        public override Terminal.Gui.Attribute GetNormalColor()
            => input.HasFocus ? GetFocusColor() : base.GetNormalColor();
    }

    public void AttachData(RemoteSessionService? remoteSessions, DeviceTopologyService? topology, RemoteTreeCache? remoteCache = null, string? selectedPeerId = null)
    {
        _selectedPeerId = selectedPeerId ?? _selectedPeerId;
        Title = _selectedPeerId == null ? "Projects & Remote" : "Peer-only chats";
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

        var newNodes = ShellTreeModel.Build(_remoteSessions, _topology, inboxUnreadCount, _remoteCache, selectedPeerId: _selectedPeerId);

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
        if (!_filtering)
        {
            _expandedKeys.Clear();
            CaptureExpandedKeys(_nodes);
        }

        _nodes = newNodes;
        _visibleNodes = _nodes;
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
        if (_filtering) ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (_tree == null) return;
        var filtering = !string.IsNullOrWhiteSpace(_search.Text?.ToString());
        if (filtering && !_filtering) { _expandedKeys.Clear(); CaptureExpandedKeys(_nodes); }
        _filtering = filtering;
        var visible = ShellTreeModel.Filter(_nodes, _search.Text?.ToString() ?? "");
        _visibleNodes = visible;
        var key = _current?.Key;
        _tree.ClearObjects(); _tree.AddObjects(visible);
        Expand(visible);
        if (key != null && ShellTreeModel.FindNode(visible, key) is { } current) _tree.GoTo(current);
        _tree.SetNeedsDisplay();
        void Expand(IEnumerable<ProjectsTreeItem> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Children.Count > 0 && (filtering || _expandedKeys.Contains(node.Key))) _tree.Expand(node);
                Expand(node.Children);
            }
        }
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
            ? ShellTreeModel.FindNewThreadForProject(_visibleNodes, selection.ProjectId ?? string.Empty)
            : ShellTreeModel.FindSelection(_visibleNodes, selection);

        if (match != null)
        {
            _current = match;
            var path = new List<ProjectsTreeItem>();
            FindPath(_visibleNodes, match, path);
            foreach (var ancestor in path.SkipLast(1)) _tree.Expand(ancestor);
            _tree.GoTo(match);
            _tree.SetNeedsDisplay();
        }
    }

    private static bool FindPath(IEnumerable<ProjectsTreeItem> nodes, ProjectsTreeItem target, List<ProjectsTreeItem> path)
    {
        foreach (var node in nodes)
        {
            path.Add(node);
            if (ReferenceEquals(node, target)) return true;
            if (FindPath(node.Children, target, path)) return true;
            path.RemoveAt(path.Count - 1);
        }
        return false;
    }

    public void FocusTree()
    {
        _tree.SetFocus();
    }

    internal void RevealPeer(string peerId)
    {
        SetCurrent(new ProjectsTreeSelection { RemoteDeviceId = peerId });
        if (_current is { RemoteDeviceId: var currentPeer } && currentPeer == peerId) _tree.Expand(_current);
        FocusTree();
    }

    public bool IsFocused()
    {
        return HasFocus || _tree.HasFocus || _search.HasFocus;
    }

    public override bool OnKeyDown(KeyEvent e)
    {
        if (!_tree.HasFocus) return base.OnKeyDown(e);
        switch (e.Key)
        {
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
        if (node == null || CanShowActions?.Invoke() == false)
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

    /// <summary>True when shape, display, activation and action context are unchanged.</summary>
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
               a.NodeType == b.NodeType && a.CanOpen == b.CanOpen &&
               a.IsCreateNewThread == b.IsCreateNewThread && a.ExpandByDefault == b.ExpandByDefault &&
               a.ProjectId == b.ProjectId && a.ProjectName == b.ProjectName &&
               a.ThreadId == b.ThreadId && a.ThreadName == b.ThreadName && a.StateFilePath == b.StateFilePath &&
               a.RemoteDeviceId == b.RemoteDeviceId && a.RemoteDeviceName == b.RemoteDeviceName &&
               a.RemoteStateId == b.RemoteStateId && a.RemoteStateName == b.RemoteStateName &&
               a.RemoteWorkingDirectory == b.RemoteWorkingDirectory && a.TopLevelAction == b.TopLevelAction &&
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
