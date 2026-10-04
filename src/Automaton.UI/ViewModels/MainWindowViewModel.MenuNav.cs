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
    // MENU NAVIGATION
    // ============================================================================



    private static string GetMenuItemSelectionKey(MenuItemModel item)
    {
        if (item.SummaryStateId != null)
        {
            return $"selection:summaries:{item.SummaryStateId}";
        }

        if (item.Project != null && item.Thread != null)
        {
            return $"selection:thread:{item.Project.Id}:{item.Thread.Id}";
        }

        if (item.Device != null)
        {
            return string.IsNullOrWhiteSpace(item.RemoteCommand)
            ? $"selection:device:{item.Device.DeviceId}"
            : $"selection:device:{item.Device.DeviceId}:{item.RemoteCommand}";
        }

        if (item.Project != null)
        {
            return $"selection:project:{item.Project.Id}:{item.ViewType}";
        }

        return $"selection:root:{item.ViewType}";
    }


    private static string GetMenuItemExpandedKey(MenuItemModel item)
    {
        if (item.SummaryStateId != null)
        {
            return $"summaries:{item.SummaryStateId}";
        }

        // For thread items (project-specific chat threads)
        if (item.Project != null && item.Thread != null)
        {
            return $"thread:{item.Project.Id}:{item.Thread.Id}";
        }
        if (item.Device != null)
        {
            return string.IsNullOrWhiteSpace(item.RemoteCommand)
            ? $"device:{item.Device.DeviceId}"
            : $"device:{item.Device.DeviceId}:{item.RemoteCommand}";
        }
        // For project items (individual projects or project-specific views)
        if (item.Project != null)
        {
            // Extract the base name from view types like "GoalsProject" -> "Goals"
            var baseViewType = item.ViewType;
            if (baseViewType.EndsWith("Project"))
            {
                baseViewType = baseViewType[..^7]; // Remove "Project" suffix
            }
            return $"project:{item.Project.Id}:{baseViewType}";
        }
        // For the Projects container (root projects node with no Project reference)
        if (item.ViewType == "Projects")
        {
            return "Projects:container";
        }
        // For other main menu items (Chat, Goals, Files, Tools, Settings)
        return item.ViewType;
    }



    private void ExpandSelectionPath(MenuItemModel? targetItem)
    {
        if (targetItem == null)
        {
            return;
        }

        ExpandSelectionPath(MenuItems, targetItem);
    }



    private void SelectMenuItem(MenuItemModel? item, bool suppressNavigation)
    {
        ExpandSelectionPath(item);
        if (suppressNavigation)
        {
            _suppressNavigationSelection++;
        }
        try
        {
            SelectedMenuItem = item;
        }
        finally
        {
            if (suppressNavigation)
            {
                _suppressNavigationSelection--;
            }
        }

        foreach (var menuItem in EnumerateMenuItems(MenuItems).ToList())
        {
            menuItem.IsSelected = ReferenceEquals(menuItem, item);
        }
    }



    /// <summary>
    /// True when the loaded session on screen is already this exact project thread, so
    /// navigating to it again would only cost a teardown and reload. A session that is
    /// missing, still loading, or remote is not a match: those genuinely need the switch.
    /// </summary>
    private bool IsAlreadyViewingProjectThread(MenuItemModel selection)
    {
        if (selection?.Project == null || selection.Thread == null)
        {
            return false;
        }

        var session = _currentChatSession;
        if (session == null || session.IsRemoteConversation || !session.IsLoaded)
        {
            return false;
        }

        var selectionKey = GetProjectSessionKey(selection.Project, selection.Thread);
        return string.Equals(session.Key, selectionKey, StringComparison.Ordinal);
    }

    private async Task RestoreMenuSelectionAsync(MenuItemModel replacementSelection)
    {
        // Add logging for diagnostics
        AutomatonDebug.Log($"[RestoreMenuSelection] ENTRY: viewType={replacementSelection.ViewType}, label={replacementSelection.Label}, remoteThreadId={replacementSelection.RemoteThreadId}");
        AutomatonDebug.Log($"[RestoreMenuSelection]   current session: IsRemote={_currentChatSession?.IsRemoteConversation}, remoteDevice={_currentChatSession?.RemoteDevice?.DeviceId}, remoteThreadId={_currentChatSession?.RemoteThreadId}");

        // Skip if already viewing this exact remote conversation to avoid forced re-switches during tree sync
        if (replacementSelection.ViewType == "RemoteConversation" && 
            _currentChatSession?.IsRemoteConversation == true &&
            _currentChatSession.RemoteDevice != null &&
            replacementSelection.Device != null &&
            string.Equals(_currentChatSession.RemoteDevice.DeviceId, replacementSelection.Device.DeviceId, StringComparison.Ordinal) &&
            string.Equals(_currentChatSession.RemoteThreadId, replacementSelection.RemoteThreadId, StringComparison.Ordinal))
        {
            AutomatonDebug.Log("[RestoreMenuSelection] SKIP: already viewing this exact remote conversation");
            SelectMenuItem(replacementSelection, suppressNavigation: true);
            return;
        }

        SelectMenuItem(replacementSelection, suppressNavigation: true);

        // Startup restore needs to drive the real content switch, not just the tree selection.
        // Calling the specific navigation methods directly avoids landing on the old workspace
        // session while the restored project thread is highlighted in the tree.
        switch (replacementSelection.ViewType)
        {
            case "ProjectThread" when replacementSelection.Project != null && replacementSelection.Thread != null:
                // Re-entering the thread that is already open tears its session down and
                // rebuilds it, so the transcript blanks for as long as the reload takes - and
                // a menu rebuild can land in the middle of a live turn. The remote branch
                // above has always skipped that case; local threads need the same guard. The
                // tree highlight was already updated by the SelectMenuItem call above.
                if (IsAlreadyViewingProjectThread(replacementSelection))
                {
                    AutomatonDebug.Log($"[RestoreMenuSelection] SKIP: already viewing project thread {replacementSelection.Thread.Id} ({replacementSelection.Label})");
                    break;
                }

                await SwitchToProjectThreadAsync(replacementSelection.Project, replacementSelection.Thread);
                break;
            case "RemoteConversation" when replacementSelection.Device != null && !string.IsNullOrWhiteSpace(replacementSelection.RemoteThreadId):
                await SwitchToRemoteConversationAsync(replacementSelection.Device, replacementSelection.RemoteThreadId, replacementSelection.Label);
                break;
            default:
                await HandleSelectedMenuItemChangedAsync(replacementSelection);
                break;
        }
    }

}
