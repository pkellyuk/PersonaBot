using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    // MESSAGE ADDITION HELPERS
    // ============================================================================


    private void AddErrorMessage(string content)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[UIUPDATE] Appending error message: {content}");
            Messages.Add(ChatMessage.ErrorMessage(content));
            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });
    }


    private void AddSystemMessage(string content)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[UIUPDATE] Appending system message: {content}");
            Messages.Add(ChatMessage.SystemMessage(content));
            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });
    }


    private void AddUserMessage(string content)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[UIUPDATE] Appending user message: {content}");
            Messages.Add(ChatMessage.UserMessage(content));
            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });
    }

}
