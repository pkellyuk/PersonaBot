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



    private async Task ContinueFromRoleFeedbackAsync(ChatSessionState session)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            session.Messages.Add(ChatMessage.SystemMessage("Role feedback received. Continuing automatically."));
            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });

        const string prompt =
        "Review the role feedback that was just added above and continue the task without waiting for further user input. " +
        "If the role asked for changes, address them. If no further action is needed, respond briefly.";

        await ProcessQueuedMessageAsync(
        session,
        prompt,
        showUserMessage: false,
        runConfiguredRolesAfterCompletion: false).ConfigureAwait(false);
    }

}
