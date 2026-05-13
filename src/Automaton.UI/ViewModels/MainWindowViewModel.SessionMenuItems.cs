using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // SESSION MENU ITEM MANAGEMENT
    // ============================================================================


    private void SetCurrentChatMenuItem(MenuItemModel? menuItem)
    {
        _currentChatMenuItem = menuItem;

        // Sync IsProcessing state
        if (_currentChatSession != null)
        {
            menuItem?.SetIsProcessing(_currentChatSession.IsProcessing);
        }
    }





    private void SyncMenuItemProcessingStates()
    {
        AutomatonDebug.Log($"[REMOTE_BUSY_TREE] SyncMenuItemProcessingStates: ENTRY sessionCount={_chatSessions.Count} (NOTE: only restores spinner from loaded ChatSessionStates; tree items without a session keep their post-rebuild IsProcessing=false)");
        foreach (var session in _chatSessions.Values)
        {
            var menuItem = FindMenuItemForSession(session.Key);
            AutomatonDebug.Log($"[REMOTE_BUSY_TREE] SyncMenuItemProcessingStates: sessionKey={session.Key} isRemote={session.IsRemoteConversation} remoteDeviceId={session.RemoteDevice?.DeviceId} remoteThreadId={session.RemoteThreadId} session.IsProcessing={session.IsProcessing} -> menuItem={(menuItem == null ? "NULL (orphan session, spinner cannot be restored)" : $"label='{menuItem.Label}' viewType={menuItem.ViewType}")}");
            menuItem?.SetIsProcessing(session.IsProcessing);
        }
        AutomatonDebug.Log($"[REMOTE_BUSY_TREE] SyncMenuItemProcessingStates: EXIT");
    }

}
