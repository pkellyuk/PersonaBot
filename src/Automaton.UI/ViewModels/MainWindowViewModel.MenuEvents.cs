using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    private void OnProjectsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (Project project in e.OldItems)
            {
                UnsubscribeFromProject(project);
            }
        }

        if (e.NewItems != null)
        {
            foreach (Project project in e.NewItems)
            {
                SubscribeToProject(project);
            }
        }

        RebuildProjectsMenu();
    }

    /// <summary>
    /// The project properties the sidebar copies into its nodes when it is built: the
    /// label, the expanded state, and the thread list. Anything else (ActiveThread on
    /// every chat switch, LastModifiedAt on every thread change) used to rebuild the
    /// whole tree for nothing - the tree reads neither.
    /// </summary>
    private static readonly HashSet<string> ProjectPropertiesShownInMenu = new(StringComparer.Ordinal)
    {
        nameof(Project.Name),
        nameof(Project.IsExpanded),
        nameof(Project.Threads)
    };

    /// <summary>
    /// The thread properties the sidebar copies into its nodes: the label, the order
    /// (newest first) and the state id its Summaries node is keyed on. Bindings to the
    /// thread itself follow its other properties without a rebuild.
    /// </summary>
    private static readonly HashSet<string> ThreadPropertiesShownInMenu = new(StringComparer.Ordinal)
    {
        nameof(ChatThread.Name),
        nameof(ChatThread.LastModifiedAt),
        nameof(ChatThread.StateFilePath)
    };

    private void OnProjectPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && !ProjectPropertiesShownInMenu.Contains(e.PropertyName))
        {
            return;
        }

        // The rebuild writes each node's expanded state back to its project first;
        // that write is the tree catching up with itself, not a change to show.
        if (_rebuildingProjectsMenu)
        {
            return;
        }

        RebuildProjectsMenu();
    }

    private void OnProjectThreadsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (ChatThread thread in e.OldItems)
            {
                UnsubscribeFromThread(thread);
            }
        }

        if (e.NewItems != null)
        {
            foreach (ChatThread thread in e.NewItems)
            {
                SubscribeToThread(thread);
            }
        }

        RebuildProjectsMenu();
    }

    private void OnThreadPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && !ThreadPropertiesShownInMenu.Contains(e.PropertyName))
        {
            return;
        }

        RebuildProjectsMenu();
    }

    private static MenuItemModel CreateDeviceChildMenuItem(string label, ConnectedDeviceInfo device, string? remoteCommand)
    {
        return new MenuItemModel(label, UiIcons.Device, "Device")
        {
            Device = device,
            RemoteCommand = remoteCommand
        };
    }

    private Project? BuildRemoteProjectSnapshot(MenuItemModel item)
    {
        if (item.Device == null || string.IsNullOrWhiteSpace(item.RemoteProjectId))
        {
            return null;
        }

        var project = new Project
        {
            Id = item.RemoteProjectId,
            Name = item.Label,
            FolderPath = item.RemoteFolderPath ?? string.Empty,
            Threads = []
        };

        var threads = _remoteDeviceThreads.TryGetValue(item.Device.DeviceId, out var items)
            ? items.Where(thread => string.Equals(thread.ProjectId, item.RemoteProjectId, StringComparison.Ordinal))
                .OrderByDescending(thread => thread.LastModifiedAt, StringComparer.Ordinal)
                .ThenBy(thread => thread.Name, StringComparer.OrdinalIgnoreCase)
            : Enumerable.Empty<RemoteThreadTreeItem>();

        foreach (var thread in threads)
        {
            project.Threads.Add(new ChatThread
            {
                Id = thread.Id,
                Name = thread.Name,
                IsAutomationEnabled = thread.AutomationEnabled,
                LastModifiedAt = DateTime.TryParse(thread.LastModifiedAt, out var lastModifiedAt) ? lastModifiedAt : DateTime.UtcNow,
                StateFilePath = thread.Id
            });
        }

        project.ActiveThread = project.Threads.FirstOrDefault();
        project.IsExpanded = true;
        return project;
    }

    private async Task<ChatThread?> CreateRemoteProjectThreadFromProjectAsync(Project project)
    {
        if (_serviceProvider == null)
        {
            return null;
        }

        var selectedItem = SelectedMenuItem;
        if (selectedItem?.Device == null || string.IsNullOrWhiteSpace(project.Id))
        {
            return null;
        }

        var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await remoteSessionService.QueryAsync(
            selectedItem.Device.DeviceId,
            selectedItem.Device.DeviceName,
            $"thread new {project.Id} --json",
            recordInSession: false,
            cancellationToken: cancellationTokenSource.Token);

        if (!result.Success)
        {
            AddErrorMessage(result.Output);
            return null;
        }

        var createdThread = JsonSerializer.Deserialize<RemoteProjectBrowserThreadItem>(result.Output);
        if (createdThread == null || string.IsNullOrWhiteSpace(createdThread.Id))
        {
            AddErrorMessage("Remote thread creation returned an empty payload.");
            return null;
        }

        return new ChatThread
        {
            Id = createdThread.Id,
            Name = createdThread.Name,
            IsAutomationEnabled = createdThread.AutomationEnabled,
            LastModifiedAt = DateTime.TryParse(createdThread.LastModifiedAt, out var lastModifiedAt) ? lastModifiedAt : DateTime.UtcNow,
            StateFilePath = createdThread.Id
        };
    }

    /// <summary>
    /// Creates a thread in a remote project that will run in a host on that same device. The
    /// thread is created there exactly as a normal one is; the only difference is the flag,
    /// which makes the open path spawn a host and route at it instead of at the device.
    /// </summary>
    private async Task<ChatThread?> CreateRemoteHeadlessProjectThreadFromProjectAsync(Project project)
    {
        AutomatonDebug.Log("[HEADLESS] CreateRemoteHeadlessProjectThreadFromProjectAsync: Entry");

        var thread = await CreateRemoteProjectThreadFromProjectAsync(project);
        if (thread == null)
        {
            AutomatonDebug.LogWarning("[HEADLESS] CreateRemoteHeadlessProjectThreadFromProjectAsync: Exit - thread was not created");
            return null;
        }

        thread.IsHeadless = true;

        AutomatonDebug.Log($"[HEADLESS] CreateRemoteHeadlessProjectThreadFromProjectAsync: Exit - {thread.Id}");
        return thread;
    }

    private static Dictionary<string, bool> CaptureExpandedStates(IEnumerable<MenuItemModel> menuItems)
    {
        var expandedStates = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var item in EnumerateMenuItems(menuItems).Where(item => item.Children.Count > 0))
        {
            expandedStates[GetMenuItemExpandedKey(item)] = item.IsExpanded;
        }

        return expandedStates;
    }

    private List<RemoteProjectTreeItem> BuildRemoteProjectSnapshot(string deviceId)
    {
        AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: ENTRY - deviceId={deviceId}");
        AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: _remoteDeviceProjects has {(_remoteDeviceProjects != null ? _remoteDeviceProjects.Count : -1)} entries");
        if (_remoteDeviceProjects.TryGetValue(deviceId, out var projects) && projects.Count > 0)
        {
            AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: found {projects.Count} projects in cache");
            return projects
                .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: no projects in cache, checking threads");
        if (!_remoteDeviceThreads.TryGetValue(deviceId, out var threads) || threads.Count == 0)
        {
            AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: no threads either, returning empty");
            return [];
        }

        AutomatonDebug.Log($"[TREEREMOTE] BuildRemoteProjectSnapshot: found {threads.Count} threads, grouping by project");
        return threads
            .GroupBy(thread => string.IsNullOrWhiteSpace(thread.ProjectId) ? "__unassigned__" : thread.ProjectId)
            .Select(group => new RemoteProjectTreeItem
            {
                Id = group.Key,
                Name = GetRemoteProjectLabel(group.First()),
                Path = group.First().ProjectPath,
                ThreadCount = group.Count()
            })
            .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string GetRemoteProjectLabel(RemoteProjectTreeItem project)
    {
        if (!string.IsNullOrWhiteSpace(project.Name))
        {
            return project.Name;
        }

        if (!string.IsNullOrWhiteSpace(project.Path))
        {
            var name = Path.GetFileName(project.Path.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        if (!string.IsNullOrWhiteSpace(project.Id))
        {
            return $"Project {project.Id[..Math.Min(8, project.Id.Length)]}";
        }

        return "Unassigned";
    }

    private MenuItemModel? FindMenuItemForSelection(string? menuItemKey, string? viewType, string? projectId, string? threadId)
    {
        if (viewType == "Welcome" || string.Equals(menuItemKey, "selection:root:Welcome", StringComparison.Ordinal))
        {
            return _welcomeMenuItem;
        }

        if (!string.IsNullOrWhiteSpace(menuItemKey))
        {
            var keyedMatch = EnumerateMenuItems(MenuItems)
                .FirstOrDefault(item => string.Equals(GetMenuItemSelectionKey(item), menuItemKey, StringComparison.Ordinal));

            if (keyedMatch != null)
            {
                return keyedMatch;
            }
        }

        if (viewType == "ProjectThread" && !string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(threadId))
        {
            return _projectsMenuItem.Children
                .SelectMany(projectItem => projectItem.Children)
                .FirstOrDefault(item => item.Project?.Id == projectId && item.Thread?.Id == threadId);
        }

        if (viewType == "Projects" && !string.IsNullOrWhiteSpace(projectId))
        {
            return _projectsMenuItem.Children.FirstOrDefault(item => item.Project?.Id == projectId) ?? _projectsMenuItem;
        }

        // Handle project-specific views that remain visible in the sidebar.
        if (viewType == "GoalsProject"
            && !string.IsNullOrWhiteSpace(projectId))
        {
            return _projectsMenuItem.Children
                .SelectMany(projectItem => projectItem.Children)
                .FirstOrDefault(item => item.Project?.Id == projectId && item.ViewType == viewType);
        }

        if ((viewType == "Device" || viewType == "DeviceDetails" || viewType == "DeviceInfo" || viewType == "RemoteConversation")
            && !string.IsNullOrWhiteSpace(menuItemKey))
        {
            return EnumerateMenuItems(_devicesMenuItem.Children)
                .FirstOrDefault(item => string.Equals(GetMenuItemSelectionKey(item), menuItemKey, StringComparison.Ordinal));
        }

        return MenuItems.FirstOrDefault(item => item.ViewType == viewType);
    }

    private MenuItemModel? FindProjectThreadMenuItem(Project project, ChatThread thread)
    {
        return _projectsMenuItem.Children
            .SelectMany(projectItem => projectItem.Children)
            .FirstOrDefault(item => item.Project?.Id == project.Id && item.Thread?.Id == thread.Id);
    }

    private MenuItemModel? FindRemoteThreadMenuItem(ConnectedDeviceInfo device, string threadId)
    {
        return EnumerateMenuItems(_devicesMenuItem.Children)
            .FirstOrDefault(item =>
                item.ViewType == "RemoteConversation" &&
                item.Device != null &&
                string.Equals(item.Device.DeviceId, device.DeviceId, StringComparison.Ordinal) &&
                string.Equals(item.RemoteThreadId, threadId, StringComparison.Ordinal));
    }

    private static bool ExpandSelectionPath(IEnumerable<MenuItemModel> items, MenuItemModel targetItem)
    {
        foreach (var item in items.ToList())
        {
            if (ReferenceEquals(item, targetItem))
            {
                return true;
            }

            if (item.Children.Count > 0 && ExpandSelectionPath(item.Children, targetItem))
            {
                item.IsExpanded = true;
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<MenuItemModel> EnumerateMenuItems(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems.ToList())
        {
            yield return menuItem;

            foreach (var child in EnumerateMenuItems(menuItem.Children))
            {
                yield return child;
            }
        }
    }

    /// <summary>
    /// Creates a unique identifier for a menu item to track expanded state
    /// </summary>

    public string? GetSelectedMenuItemKey()
    {
        return SelectedMenuItem == null ? null : GetMenuItemSelectionKey(SelectedMenuItem);
    }

    /// <summary>
    /// Saves the expanded state of all menu items to the settings
    /// </summary>

    /// <summary>
    /// Restores the expanded state of menu items from settings
    /// </summary>



}
