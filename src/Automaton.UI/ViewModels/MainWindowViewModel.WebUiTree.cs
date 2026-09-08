using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The navigation tree the WebUI shows, and the navigation a browser can drive.
/// </summary>
/// <remarks>
/// <para>
/// The tree is a projection of <see cref="MainWindowViewModel.MenuItems"/> - the
/// very collection the desktop sidebar binds to. That is the whole trick: local
/// projects, their threads, connected devices and their remote threads are
/// already assembled there, each node already carries a stable selection key, and
/// <c>FindMenuItemForSelection</c> already turns a key back into a node. So a
/// browser's click becomes the same navigation a desktop click performs, remote
/// devices included, with no second tree to build or keep in step.
/// </para>
/// <para>
/// Nodes that cannot be usefully driven from a browser are pruned (see
/// <see cref="IsWebUiNavigable"/>): a Settings pane or a file browser rendered as
/// a bare label would be a dead end, since the Shell can only draw a chat.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    /// <summary>Guards the recursive re-subscription in <see cref="ResubscribeTreeWatch"/>.</summary>
    private readonly object _webUiTreeLock = new();
    private readonly List<INotifyCollectionChanged> _webUiTreeWatched = [];
    private DispatcherTimer? _webUiTreeTimer;

    /// <inheritdoc />
    public event EventHandler? TreeChanged;

    /// <summary>
    /// View types that make sense as a destination in a browser. Everything else
    /// is structure (a project or device grouping) or a desktop-only pane.
    /// </summary>
    /// <remarks>
    /// Welcome is deliberately excluded even though the desktop lists it.
    /// Selecting it does not clear the current session - navigation returns early
    /// for that view - so in a browser it would look like "leave this chat" while
    /// actually leaving the old transcript on screen and still routing sends to
    /// it. A node that lies about where it takes you is worse than no node.
    /// </remarks>
    private static bool IsWebUiNavigable(MenuItemModel item) =>
        item.Thread is not null                     // a local chat thread
        || item.RemoteThreadId is not null          // a thread on another device
        || item.ViewType is "RemoteConversation";

    /// <inheritdoc />
    public string BuildTreeJson()
    {
        // Snapshot on the UI thread: MenuItems and its nested Children are
        // Avalonia collections mutated there, and a browser can ask at any time.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildTreeJson);
        }

        try
        {
            var roots = MenuItems
                .Select(ProjectTreeNode)
                .Where(node => node is not null)
                .ToList();

            return JsonSerializer.Serialize(new { @event = "TreeUpdate", nodes = roots });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] tree projection failed: {ex.Message}");
            return JsonSerializer.Serialize(new { @event = "TreeUpdate", nodes = Array.Empty<object>() });
        }
    }

    /// <summary>
    /// Projects one node and its descendants, or null when the whole branch has
    /// nothing a browser could open.
    /// </summary>
    private object? ProjectTreeNode(MenuItemModel item)
    {
        var children = item.Children
            .Select(ProjectTreeNode)
            .Where(child => child is not null)
            .ToList();

        bool navigable = IsWebUiNavigable(item);

        // A grouping with no reachable descendants is noise in a browser.
        if (!navigable && children.Count == 0)
        {
            return null;
        }

        return new
        {
            key = GetMenuItemSelectionKey(item),
            label = item.Label,
            kind = DescribeNodeKind(item),
            navigable,
            selected = item.IsSelected,
            expanded = item.IsExpanded,
            busy = item.IsProcessing,
            children,
        };
    }

    /// <summary>A coarse type the Shell uses to pick an icon.</summary>
    private static string DescribeNodeKind(MenuItemModel item)
    {
        if (item.Thread is not null || item.RemoteThreadId is not null)
        {
            return "thread";
        }

        if (item.Device is not null)
        {
            return "device";
        }

        return item.Project is not null ? "project" : "group";
    }

    /// <inheritdoc />
    public async Task SelectNodeAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // The same lookup and the same selection call the desktop sidebar
            // makes, so a browser click and a desktop click are one code path -
            // including everything navigation does for remote conversations.
            var item = FindMenuItemForSelection(key, viewType: null, projectId: null, threadId: null);
            if (item is null)
            {
                AutomatonDebug.LogWarning($"[WebUi] select ignored - no tree node for key '{key}'");
                return;
            }

            AutomatonDebug.Log($"[WebUi] browser selected '{item.Label}' ({key})");
            SelectMenuItem(item, suppressNavigation: false);
        });
    }

    /// <summary>
    /// Opens a conversation by its persistence state id, on the UI thread, by
    /// the same path the desktop's Calendar and search dialog use - so a thread
    /// in the tree is selected there, the workspace chat becomes the welcome
    /// view, and anything else opens read-only.
    /// </summary>
    public async Task OpenConversationAsync(string stateId)
    {
        AutomatonDebug.Log($"[WebUi] OpenConversationAsync: Entry - stateId='{stateId}'");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning("[WebUi] OpenConversationAsync: Exit - blank state id ignored");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                await OpenConversationByStateIdAsync(stateId);
                AutomatonDebug.Log($"[WebUi] OpenConversationAsync: Exit - opened '{stateId}'");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[WebUi] OpenConversationAsync: Exit - could not open '{stateId}': {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Starts watching the tree for browsers. Called alongside the transcript
    /// mirror once the master decides to serve them.
    /// </summary>
    private void StartWebUiTreeWatch()
    {
        ResubscribeTreeWatch();
        AutomatonDebug.Log("[WebUi] tree watch started");
    }

    /// <summary>
    /// Subscribes to every <c>Children</c> collection in the tree. Threads and
    /// devices come and go at any depth, and there is no single notification for
    /// "the tree changed", so the whole thing is re-walked whenever any level
    /// reports a change.
    /// </summary>
    private void ResubscribeTreeWatch()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ResubscribeTreeWatch);
            return;
        }

        lock (_webUiTreeLock)
        {
            foreach (var collection in _webUiTreeWatched)
            {
                collection.CollectionChanged -= OnWebUiTreeCollectionChanged;
            }

            _webUiTreeWatched.Clear();

            Watch(MenuItems);

            void Watch(IEnumerable<MenuItemModel> items)
            {
                if (items is INotifyCollectionChanged observable)
                {
                    observable.CollectionChanged += OnWebUiTreeCollectionChanged;
                    _webUiTreeWatched.Add(observable);
                }

                foreach (var item in items)
                {
                    Watch(item.Children);
                }
            }
        }
    }

    private void OnWebUiTreeCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // New branches need watching too, so rebuild the subscriptions before
        // announcing the change.
        ResubscribeTreeWatch();
        RaiseWebUiTreeChanged();
    }

    /// <summary>
    /// Debounced, for the same reason the transcript notification is: loading a
    /// project rebuilds whole branches, and each removal and insertion would
    /// otherwise fan a full tree out to every connected browser.
    /// </summary>
    internal void RaiseWebUiTreeChanged()
    {
        if (TreeChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiTreeChanged);
            return;
        }

        _webUiTreeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _webUiTreeTimer.Stop();
        _webUiTreeTimer.Tick -= OnWebUiTreeTick;
        _webUiTreeTimer.Tick += OnWebUiTreeTick;
        _webUiTreeTimer.Start();
    }

    private void OnWebUiTreeTick(object? sender, EventArgs e)
    {
        _webUiTreeTimer?.Stop();

        try
        {
            TreeChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A browser transport fault must never propagate into the view-model.
            AutomatonDebug.LogWarning($"[WebUi] tree notification failed: {ex.Message}");
        }
    }
}
