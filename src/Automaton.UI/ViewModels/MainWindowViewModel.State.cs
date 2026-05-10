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
    // STATE MANAGEMENT
    // ============================================================================


    public void RestoreExpandedStates(AppSettings settings)
    {
        if (settings.ExpandedMenuItems.Count == 0)
        {
            return;
        }

        // Restore main menu items
        foreach (var menuItem in MenuItems)
        {
            var key = GetMenuItemExpandedKey(menuItem);
            if (settings.ExpandedMenuItems.TryGetValue(key, out var isExpanded))
            {
                menuItem.IsExpanded = isExpanded;
            }
        }

        // Restore project children
        foreach (var projectItem in _projectsMenuItem.Children)
        {
            var key = GetMenuItemExpandedKey(projectItem);
            if (settings.ExpandedMenuItems.TryGetValue(key, out var isExpanded))
            {
                projectItem.IsExpanded = isExpanded;
            }

            foreach (var child in projectItem.Children)
            {
                var childKey = GetMenuItemExpandedKey(child);
                if (settings.ExpandedMenuItems.TryGetValue(childKey, out var childExpanded))
                {
                    child.IsExpanded = childExpanded;
                }
            }
        }

        foreach (var deviceItem in _devicesMenuItem.Children)
        {
            var key = GetMenuItemExpandedKey(deviceItem);
            if (settings.ExpandedMenuItems.TryGetValue(key, out var isExpanded))
            {
                deviceItem.IsExpanded = isExpanded;
            }

            foreach (var child in deviceItem.Children.Where(child => child.Children.Count > 0))
            {
                var childKey = GetMenuItemExpandedKey(child);
                if (settings.ExpandedMenuItems.TryGetValue(childKey, out var childExpanded))
                {
                    child.IsExpanded = childExpanded;
                }
            }
        }
    }


    public void SaveExpandedStates(AppSettings settings)
    {
        settings.ExpandedMenuItems.Clear();

        // Save expanded state for main menu items
        foreach (var menuItem in MenuItems)
        {
            var key = GetMenuItemExpandedKey(menuItem);
            settings.ExpandedMenuItems[key] = menuItem.IsExpanded;
            AutomatonDebug.Log($"[SaveExpanded] Saving main menu: {key} = {menuItem.IsExpanded}");
        }

        // Save expanded state for project children
        foreach (var projectItem in _projectsMenuItem.Children)
        {
            var projectKey = GetMenuItemExpandedKey(projectItem);
            settings.ExpandedMenuItems[projectKey] = projectItem.IsExpanded;
            AutomatonDebug.Log($"[SaveExpanded] Saving project: {projectKey} = {projectItem.IsExpanded}");

            foreach (var child in projectItem.Children)
            {
                var childKey = GetMenuItemExpandedKey(child);
                settings.ExpandedMenuItems[childKey] = child.IsExpanded;
                AutomatonDebug.Log($"[SaveExpanded] Saving child: {childKey} = {child.IsExpanded}");
            }
        }

        foreach (var deviceItem in _devicesMenuItem.Children)
        {
            var deviceKey = GetMenuItemExpandedKey(deviceItem);
            settings.ExpandedMenuItems[deviceKey] = deviceItem.IsExpanded;
            AutomatonDebug.Log($"[SaveExpanded] Saving device: {deviceKey} = {deviceItem.IsExpanded}");

            foreach (var child in deviceItem.Children.Where(child => child.Children.Count > 0))
            {
                var childKey = GetMenuItemExpandedKey(child);
                settings.ExpandedMenuItems[childKey] = child.IsExpanded;
                AutomatonDebug.Log($"[SaveExpanded] Saving device child: {childKey} = {child.IsExpanded}");
            }
        }

        AutomatonDebug.Log($"[SaveExpanded] Total saved: {settings.ExpandedMenuItems.Count} items");
    }

}
