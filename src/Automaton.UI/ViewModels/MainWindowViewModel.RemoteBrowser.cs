using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
    // REMOTE PROJECT BROWSER
    // ============================================================================



    private static string GetRemoteProjectLabel(RemoteThreadTreeItem thread)
    {
        if (!string.IsNullOrWhiteSpace(thread.ProjectName))
        {
            return thread.ProjectName;
        }

        if (!string.IsNullOrWhiteSpace(thread.ProjectPath))
        {
            var name = Path.GetFileName(thread.ProjectPath.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        if (!string.IsNullOrWhiteSpace(thread.ProjectId))
        {
            return $"Project {thread.ProjectId[..Math.Min(8, thread.ProjectId.Length)]}";
        }

        return "Unassigned";
    }



    private async Task OpenRemoteProjectThreadFromProjectAsync(Project project, ChatThread thread)
    {
        var selectedItem = SelectedMenuItem;
        if (selectedItem?.Device == null)
        {
            return;
        }

        // A headless remote thread opens against a host on the owning device rather than the
        // device itself. Both keep conversation state in that machine's store keyed by the
        // same thread id, so the host sees exactly the same conversation.
        var target = await ResolveRemoteThreadTargetAsync(selectedItem.Device, thread.Id, thread.IsHeadless);

        await OpenRemoteProjectThreadForDeviceAsync(target, thread.Id, thread.Name);
    }



    private async Task CreateRemoteProjectThreadAsync()
    {
        if (_serviceProvider == null)
        {
            return;
        }

        var selectedItem = SelectedMenuItem;
        if (selectedItem?.Device == null || string.IsNullOrWhiteSpace(selectedItem.RemoteProjectId))
        {
            return;
        }

        var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await remoteSessionService.QueryAsync(
        selectedItem.Device.DeviceId,
        selectedItem.Device.DeviceName,
        $"thread new {selectedItem.RemoteProjectId} --json",
        recordInSession: false,
        cancellationToken: cancellationTokenSource.Token);

        if (!result.Success)
        {
            AddErrorMessage(result.Output);
            return;
        }

        var thread = JsonSerializer.Deserialize<RemoteProjectBrowserThreadItem>(result.Output);
        if (thread == null || string.IsNullOrWhiteSpace(thread.Id))
        {
            AddErrorMessage("Remote thread creation returned an empty payload.");
            return;
        }

        await OpenRemoteProjectThreadForDeviceAsync(selectedItem.Device, thread.Id, thread.Name);
    }



    private async Task OpenRemoteProjectThreadAsync(RemoteProjectBrowserThreadItem? thread)
    {
        if (thread == null)
        {
            return;
        }

        var selectedItem = SelectedMenuItem;
        if (selectedItem?.Device == null)
        {
            return;
        }

        await OpenRemoteProjectThreadForDeviceAsync(selectedItem.Device, thread.Id, thread.Name);
    }



    private async Task OpenRemoteProjectThreadForDeviceAsync(ConnectedDeviceInfo device, string threadId, string threadName)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        var threadMenuItem = FindRemoteThreadMenuItem(device, threadId)
            ?? new MenuItemModel(threadName, UiIcons.Chat, "RemoteConversation")
            {
                Device = device,
                RemoteCommand = $"conversation {threadId}",
                RemoteThreadId = threadId
            };

        if (!ReferenceEquals(SelectedMenuItem, threadMenuItem))
        {
            SelectMenuItem(threadMenuItem, suppressNavigation: false);
            return;
        }

        await SwitchToRemoteConversationAsync(device, threadId, threadName);
    }



    private void RefreshActiveRemoteProjectBrowser()
    {
        var selectedItem = SelectedMenuItem;
        if (selectedItem?.ViewType != "DeviceInfo" ||
        selectedItem.Device == null ||
        string.IsNullOrWhiteSpace(selectedItem.RemoteProjectId))
        {
            return;
        }

        PopulateRemoteProjectBrowserThreads(selectedItem.Device.DeviceId, selectedItem.RemoteProjectId);
        var remoteProject = BuildRemoteProjectSnapshot(selectedItem);
        if (remoteProject != null)
        {
            RemoteProjectsViewModel?.ShowProject(remoteProject, selectedItem.Device.DeviceName);
        }
    }



    private void PopulateRemoteProjectBrowserThreads(string deviceId, string projectId)
    {
        var threads = _remoteDeviceThreads.TryGetValue(deviceId, out var items)
        ? items.Where(thread => string.Equals(thread.ProjectId, projectId, StringComparison.Ordinal))
        .OrderByDescending(thread => thread.LastModifiedAt, StringComparer.Ordinal)
        .ThenBy(thread => thread.Name, StringComparer.OrdinalIgnoreCase)
        .Select(thread => new RemoteProjectBrowserThreadItem
        {
            Id = thread.Id,
            Name = thread.Name,
            LastModifiedAt = thread.LastModifiedAt,
            AutomationEnabled = thread.AutomationEnabled
        })
        .ToList()
        : [];

        RemoteProjectThreads.Clear();
        foreach (var thread in threads)
        {
            RemoteProjectThreads.Add(thread);
        }
        OnPropertyChanged(nameof(HasRemoteProjectThreads));
    }



    private async Task ShowRemoteProjectBrowserAsync(MenuItemModel item)
    {
        if (item.Device == null || string.IsNullOrWhiteSpace(item.RemoteProjectId))
        {
            StatusText = item.Label;
            return;
        }

        RemoteProjectBrowserTitle = item.Label;
        RemoteProjectBrowserPath = item.RemoteFolderPath ?? string.Empty;
        RemoteProjectBrowserDeviceName = item.Device.DeviceName;
        PopulateRemoteProjectBrowserThreads(item.Device.DeviceId, item.RemoteProjectId);
        var remoteProject = BuildRemoteProjectSnapshot(item);
        if (remoteProject != null)
        {
            RemoteProjectsViewModel?.ShowProject(remoteProject, item.Device.DeviceName);
        }

        StatusText = $"Remote project: {item.Label}";
        await Task.CompletedTask;
    }



    private void PopulateRemoteProjectNodes(
    MenuItemModel deviceMenuItem,
    ConnectedDeviceInfo device,
    IReadOnlyDictionary<string, bool> expandedStates)
    {
        AutomatonDebug.Log($"[TREEREMOTE] PopulateRemoteProjectNodes: ENTRY - device={device.DeviceName} ({device.DeviceId})");
        var projects = BuildRemoteProjectSnapshot(device.DeviceId);
        AutomatonDebug.Log($"[TREEREMOTE] PopulateRemoteProjectNodes: BuildRemoteProjectSnapshot returned {projects.Count} projects for device {device.DeviceId}");
        if (projects.Count == 0)
        {
            AutomatonDebug.Log($"[TREEREMOTE] PopulateRemoteProjectNodes: no projects, skipping");
            return;
        }

        foreach (var project in projects)
        {
            var projectItem = new MenuItemModel(GetRemoteProjectLabel(project), UiIcons.Projects, "DeviceInfo")
            {
                Device = device,
                RemoteProjectId = project.Id,
                RemoteFolderPath = project.Path,
                RemoteCommand = $"threads {project.Id}"
            };

            if (_remoteDeviceThreads.TryGetValue(device.DeviceId, out var threads))
            {
                var threadItems = threads
                .Where(thread => string.Equals(thread.ProjectId, project.Id, StringComparison.Ordinal))
                .OrderByDescending(thread => thread.LastModifiedAt, StringComparer.Ordinal)
                .ThenBy(thread => thread.Name, StringComparer.OrdinalIgnoreCase)
                .Select(thread =>
                {
                    var label = thread.AutomationEnabled
        ? $"{thread.Name} [auto]"
        : thread.Name;

                    var menuItem = new MenuItemModel(label, UiIcons.Chat, "RemoteConversation")
                    {
                        Device = device,
                        RemoteCommand = $"conversation {thread.Id}",
                        RemoteThreadId = thread.Id
                    };

                    // Seed the spinner from the live busy cache so tree rebuilds don't
                    // drop the spinner for conversations that are currently generating but
                    // have no loaded ChatSessionState for SyncMenuItemProcessingStates to
                    // restore from.
                    var cachedBusy = TryGetRemoteBusyCache(device.DeviceId, thread.Id);
                    if (cachedBusy != null && cachedBusy.IsProcessing)
                    {
                        menuItem.SetIsProcessing(true);
                    }
                    AutomatonDebug.Log($"[REMOTE_BUSY_TREE] Created RemoteConversation menu item: label='{label}' deviceId={device.DeviceId} remoteThreadId={thread.Id} cacheBusy={(cachedBusy == null ? "<no-cache>" : cachedBusy.IsProcessing.ToString())} initialIsProcessing={menuItem.IsProcessing}");
                    return menuItem;
                });

                projectItem.Children.ReplaceAll([.. projectItem.Children, .. threadItems]);
            }

            if (expandedStates.TryGetValue(GetMenuItemExpandedKey(projectItem), out var isExpanded))
            {
                projectItem.IsExpanded = isExpanded;
            }

            deviceMenuItem.Children.Add(projectItem);
        }
    }

}
