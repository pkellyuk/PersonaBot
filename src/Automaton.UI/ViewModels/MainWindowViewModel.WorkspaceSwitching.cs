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
    // WORKSPACE AND SESSION SWITCHING
    // ============================================================================








    private async Task SwitchToWorkspaceChatAsync()
    {
        if (_currentChatSession != null)
        {
            await SaveConversationStateAsync(_currentChatSession, updateMetadata: false);
        }

        _activeProject = null;
        _activeChatThread = null;

        var session = GetOrCreateSession(GetWorkspaceSessionKey(), _workingDirectory, "desktop-conversation-state.json");
        SetCurrentSession(session);

        // Check if session already has messages (either loaded from persistence or added)
        var hasMessages = session.Messages.Count > 0;

        // If not already loaded, try to load from persistence
        if (!session.IsLoaded)
        {
            await LoadConversationTranscriptAsync(session, "Workspace Chat");
        }

        // Add welcome message if no messages were loaded or already exist
        if (session.Messages.Count == 0)
        {
            AddSystemMessage("Opened workspace chat.");
        }
        SetActiveChatUseRoles(session.UseRolesEnabled);
        RefreshChatModelOptions(session);

        IsProjectThreadActive = false;
        ActiveProjectName = "Workspace Chat";
        ActiveThreadName = "Default Session";
        ActiveConversationPath = _workingDirectory;
        SetActiveThreadAutomationToggle(false);
        UpdateSessionStatus(session, "Workspace Chat", session.IsProcessing);
        UpdateSessionContextUsage(session);
        UpdateAutomationLoopTimerState();
    }

}
