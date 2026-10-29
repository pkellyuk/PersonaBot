using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // MENU BUILDING
    // ============================================================================



    private void RebuildDevicesMenu()
    {
        AutomatonDebug.Log("[TREEREMOTE] RebuildDevicesMenu: ENTRY");
        if (_deviceTopologyService == null)
        {
            AutomatonDebug.Log("[TREEREMOTE] RebuildDevicesMenu: topology is null, returning");
            return;
        }

        var hadSavedSelection =
        _savedSelectedMenuItemKey != null ||
        _savedSelectedViewType != null ||
        _savedSelectedProjectId != null ||
        _savedSelectedThreadId != null;
        var selectedMenuItemKey = _savedSelectedMenuItemKey ?? GetSelectedMenuItemKey();
        var selectedViewType = _savedSelectedViewType ?? SelectedMenuItem?.ViewType;
        var selectedProjectId = _savedSelectedProjectId ?? SelectedMenuItem?.Project?.Id;
        var selectedThreadId = _savedSelectedThreadId ?? SelectedMenuItem?.Thread?.Id;
        var expandedStates = CaptureExpandedStates(_devicesMenuItem.Children);
        var devices = _deviceTopologyService.Devices
        .Where(device => !string.Equals(device.DeviceId, _localDeviceId, StringComparison.Ordinal))
        .ToList();
        var deviceMenuItems = new List<MenuItemModel>();

        AutomatonDebug.Log($"[TREEREMOTE] RebuildDevicesMenu: found {devices.Count} devices, _localDeviceId={_localDeviceId}");

        foreach (var device in devices)
        {
            var label = device.Role == "master"
            ? $"{device.DeviceName} (master)"
            : device.DeviceName;

            var deviceMenuItem = new MenuItemModel(label, UiIcons.Device, "DeviceDetails")
            {
                Device = device
            };

            AutomatonDebug.Log($"[TREEREMOTE] RebuildDevicesMenu: processing device {device.DeviceName} ({device.DeviceId})");
            PopulateRemoteProjectNodes(deviceMenuItem, device, expandedStates);
            AutomatonDebug.Log($"[TREEREMOTE] RebuildDevicesMenu: deviceMenuItem has {deviceMenuItem.Children.Count} children");
            deviceMenuItem.IsExpanded = expandedStates.TryGetValue(GetMenuItemExpandedKey(deviceMenuItem), out var isExpanded)
            ? isExpanded
            : true;
            deviceMenuItems.Add(deviceMenuItem);
        }

        // Suppress navigation during collection replacement only. The TreeView fires
        // SelectedItem changes when old items are removed; we don't want those to
        // trigger HandleSelectedMenuItemChangedAsync → navigation away.
        _suppressNavigationSelection++;
        try
        {
            _devicesMenuItem.Children.ReplaceAll(deviceMenuItems);
            SyncMenuItemProcessingStates();
        }
        finally
        {
            _suppressNavigationSelection--;
        }

        // Restore selection. Since RebuildDevicesMenu is now guarded by the
        // fingerprint check in OnTreeResponseReceived, this code only runs when
        // the tree actually changed — not on every poll tick.
        var isDeviceRelatedSelection = selectedViewType is "Device" or "DeviceDetails" or "DeviceInfo" or "RemoteConversation";
        if (isDeviceRelatedSelection)
        {
            var replacementSelection = FindMenuItemForSelection(selectedMenuItemKey, selectedViewType, selectedProjectId, selectedThreadId);
            if (replacementSelection != null)
            {
                SelectMenuItem(replacementSelection, suppressNavigation: true);
            }
        }
        AutomatonDebug.Log($"[TREEREMOTE] RebuildDevicesMenu: EXIT - created {deviceMenuItems.Count} device menu items");
    }



    // While above zero, RebuildProjectsMenu only counts the request; see RebuildProjectsMenuOnce.
    private int _projectsMenuRebuildDeferrals;
    private int _projectsMenuRebuildsDeferred;

    // True while RebuildProjectsMenu runs, so the expanded-state write-back at its start
    // does not re-enter it through OnProjectPropertyChanged.
    private bool _rebuildingProjectsMenu;

    /// <summary>
    /// Makes several changes to the in-memory tree and rebuilds the sidebar once at the
    /// end. Each change raises its own collection or property event, and each of those
    /// rebuilt the whole tree: archiving, renaming or removing one chat rebuilt every
    /// project and chat three times over on the UI thread.
    /// </summary>
    private void RebuildProjectsMenuOnce(string reason, Action changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        _projectsMenuRebuildDeferrals++;
        try
        {
            changes();
        }
        finally
        {
            _projectsMenuRebuildDeferrals--;
        }

        if (_projectsMenuRebuildDeferrals > 0)
        {
            // Nested inside another batch: that one rebuilds when it ends.
            _projectsMenuRebuildsDeferred++;
            AutomatonDebug.Log($"[RebuildMenu] RebuildProjectsMenuOnce: '{reason}' nested, left to the outer batch");
            return;
        }

        var deferred = _projectsMenuRebuildsDeferred;
        _projectsMenuRebuildsDeferred = 0;
        AutomatonDebug.Log($"[RebuildMenu] RebuildProjectsMenuOnce: '{reason}' - {deferred} rebuild request(s) folded into one");
        RebuildProjectsMenu();
    }

    private void RebuildProjectsMenu()
    {
        if (ProjectsViewModel == null)
        {
            return;
        }

        if (_projectsMenuRebuildDeferrals > 0)
        {
            _projectsMenuRebuildsDeferred++;
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        _rebuildingProjectsMenu = true;
        try
        {
            RebuildProjectsMenuCore();
        }
        finally
        {
            _rebuildingProjectsMenu = false;
        }

        AutomatonDebug.Log($"[RebuildMenu] RebuildProjectsMenu: Exit - {_projectsMenuItem.Children.Count} project(s), {ProjectsViewModel.Projects.Sum(project => project.Threads.Count)} chat(s) in {stopwatch.ElapsedMilliseconds} ms");
    }

    private void RebuildProjectsMenuCore()
    {
        OnPropertyChanged(nameof(HasProjects));

        // Use saved selection info if available (restored from settings), otherwise use current selection
        var selectedMenuItemKey = _savedSelectedMenuItemKey ?? GetSelectedMenuItemKey();
        var selectedViewType = _savedSelectedViewType ?? SelectedMenuItem?.ViewType;
        var selectedProjectId = _savedSelectedProjectId ?? SelectedMenuItem?.Project?.Id;
        var selectedThreadId = _savedSelectedThreadId ?? SelectedMenuItem?.Thread?.Id;

        // Keep saved selection around until we actually find the target item.
        var hasRestoredSelection = _savedSelectedMenuItemKey != null || _savedSelectedViewType != null || _savedSelectedProjectId != null || _savedSelectedThreadId != null;

        // Check if we have saved expanded states to restore
        var hasSavedExpandedStates = _savedExpandedMenuItems != null && _savedExpandedMenuItems.Count > 0;
        var savedExpandedToClear = _savedExpandedMenuItems;
        _savedExpandedMenuItems = null; // Clear after first use

        // Save current expanded states before clearing
        foreach (var existingProjectMenuItem in _projectsMenuItem.Children.Where(item => item.Project != null).ToList())
        {
            existingProjectMenuItem.Project!.IsExpanded = existingProjectMenuItem.IsExpanded;
        }

        // Suppress navigation during the entire clear + rebuild + restore sequence.
        // See RebuildDevicesMenu for the detailed rationale.
        _suppressNavigationSelection++;
        try
        {
            _projectsMenuItem.Children.Clear();
        }
        finally
        {
            _suppressNavigationSelection--;
        }

        // Projects are listed by name, not by recency. A tree that reorders itself
        // as you work gives a project no fixed position, so finding one you used
        // yesterday means reading the whole list. Alphabetical means it is always
        // where you left it. Chat threads inside a project keep their
        // most-recently-modified-first order below - that ordering is useful
        // because a project's own threads are what you were just working on.
        foreach (var project in ProjectsViewModel.Projects
                     .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                     .ToList())
        {
            AutomatonDebug.Log($"[RebuildMenu] Processing project: {project.Name}, Threads.Count={project.Threads.Count}");

            // Determine if this project should be expanded
            var projectKey = $"project:{project.Id}:Projects";
            var shouldBeExpanded = savedExpandedToClear?.TryGetValue(projectKey, out var expanded) == true
            ? expanded
            : project.IsExpanded;

            var projectMenuItem = new MenuItemModel(project.Name, UiIcons.Projects, "Projects")
            {
                Project = project,
                IsExpanded = shouldBeExpanded
            };

            // Add project-specific views that should appear in the sidebar.
            var goalsKey = $"project:{project.Id}:Goals";
            var goalsExpanded = savedExpandedToClear?.TryGetValue(goalsKey, out var ge) == true ? ge : false;
            AutomatonDebug.Log($"[RebuildMenu]   Goals key={goalsKey}, expanded={goalsExpanded}");
            var goalsItem = new MenuItemModel("Goals", UiIcons.Goals, "GoalsProject") { Project = project };
            goalsItem.IsExpanded = goalsExpanded;
            projectMenuItem.Children.Add(goalsItem);

            // Calendar is a single global node (see MenuItems) — calendar tasks/watches are
            // workspace-wide, not per-project, so it no longer appears under each project.

            // Add chat threads under the project
            foreach (var thread in project.Threads.OrderByDescending(t => t.LastModifiedAt))
            {
                var threadKey = $"thread:{project.Id}:{thread.Id}";
                var threadExpanded = savedExpandedToClear?.TryGetValue(threadKey, out var tre) == true ? tre : false;
                AutomatonDebug.Log($"[RebuildMenu]   Thread {thread.Name}: id={thread.Id}, key={threadKey}, expanded={threadExpanded}");
                var threadItem = new MenuItemModel(thread.Name, UiIcons.Chat, "ProjectThread")
                {
                    Project = project,
                    Thread = thread
                };
                threadItem.IsExpanded = threadExpanded;
                projectMenuItem.Children.Add(threadItem);
            }

            _projectsMenuItem.Children.Add(projectMenuItem);
        }

        SyncMenuItemProcessingStates();

        // The thread items were just rebuilt without their Summaries nodes.
        RefreshSummaryNodes();

        // Restore expanded states for main menu items (like Projects menu item itself)
        if (hasSavedExpandedStates && savedExpandedToClear != null)
        {
            AutomatonDebug.Log($"[RebuildMenu] Restoring main menu expanded states from saved data:");
            foreach (var menuItem in MenuItems)
            {
                var key = GetMenuItemExpandedKey(menuItem);
                AutomatonDebug.Log($"[RebuildMenu] Checking main menu key: {key}");
                if (savedExpandedToClear.TryGetValue(key, out var isExpanded))
                {
                    menuItem.IsExpanded = isExpanded;
                    AutomatonDebug.Log($"[RebuildMenu] Restored main menu {key} = {isExpanded}");
                }
            }
        }
        else
        {
            AutomatonDebug.Log($"[RebuildMenu] No saved expanded states to restore (hasSavedExpandedStates={hasSavedExpandedStates})");
        }

        var replacementSelection = FindMenuItemForSelection(selectedMenuItemKey, selectedViewType, selectedProjectId, selectedThreadId);
        if (replacementSelection != null && !ReferenceEquals(SelectedMenuItem, replacementSelection))
        {
            if (_suppressProjectMenuSelectionRestore > 0)
            {
                SelectMenuItem(replacementSelection, suppressNavigation: true);
            }
            else
            {
                RestoreMenuSelectionAsync(replacementSelection).FireAndForget();
            }

            if (hasRestoredSelection)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] Restored menu selection: key={selectedMenuItemKey}, {selectedViewType}, project={selectedProjectId}, thread={selectedThreadId}");
            }
        }

        if (replacementSelection != null)
        {
            _savedSelectedMenuItemKey = null;
            _savedSelectedViewType = null;
            _savedSelectedProjectId = null;
            _savedSelectedThreadId = null;
        }
        else if (SelectedMenuItem == null)
        {
            SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
        }
        else
        {
            // replacementSelection == null but SelectedMenuItem != null
            // This can happen when the last thread in a project was deleted
            // Update IsSelected flags without triggering navigation
            foreach (var menuItem in EnumerateMenuItems(MenuItems).ToList())
            {
                menuItem.IsSelected = ReferenceEquals(menuItem, SelectedMenuItem);
            }
        }

        if (hasSavedExpandedStates)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Restored expanded menu states for projects");
        }
    }

}
