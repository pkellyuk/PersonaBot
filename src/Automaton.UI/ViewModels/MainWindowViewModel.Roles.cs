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
    // ROLES AND AUTOMATION
    // ============================================================================



    /// <summary>
    /// Resumes an in-process (Auto/Dream) turn once its roles have replied. Host-run
    /// chats do the equivalent inside RemoteConversationService, so this is only
    /// reached from the local generation path.
    /// </summary>
    private async Task ContinueFromRoleFeedbackAsync(ChatSessionState session)
    {
        AutomatonDebug.Log($"[Roles] Enter {nameof(ContinueFromRoleFeedbackAsync)} - sessionNull={session == null}");

        if (session == null)
        {
            AutomatonDebug.LogWarning($"[Roles] Exit {nameof(ContinueFromRoleFeedbackAsync)} - session was null");
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            session.Messages.Add(ChatMessage.SystemMessage("Role feedback received. Continuing automatically."));
            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });

        // The continuation turn must not run roles again, or every role response
        // would trigger another round of them.
        await ProcessQueuedMessageAsync(
        session,
        RoleExecutionService.ContinuationPrompt,
        showUserMessage: false,
        runConfiguredRolesAfterCompletion: false).ConfigureAwait(false);

        AutomatonDebug.Log($"[Roles] Exit {nameof(ContinueFromRoleFeedbackAsync)}");
    }

}
