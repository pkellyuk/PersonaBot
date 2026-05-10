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
    // MESSAGE VISIBILITY AND SETTING HELPERS
    // ============================================================================


    private void SetActiveChatShowToolCalls(bool value)
    {
        _suppressShowToolCallsChange = true;
        try
        {
            ActiveChatShowToolCalls = value;
        }
        finally
        {
            _suppressShowToolCallsChange = false;
        }
    }


    private void SetActiveChatShowThinking(bool value)
    {
        _suppressShowThinkingChange = true;
        try
        {
            ActiveChatShowThinking = value;
        }
        finally
        {
            _suppressShowThinkingChange = false;
        }
    }


    private void SetActiveChatCollapseThinking(bool value)
    {
        _suppressCollapseThinkingChange = true;
        try
        {
            ActiveChatCollapseThinking = value;
        }
        finally
        {
            _suppressCollapseThinkingChange = false;
        }
    }


    private void SetActiveChatCollapseToolCalls(bool value)
    {
        _suppressCollapseToolCallsChange = true;
        try
        {
            ActiveChatCollapseToolCalls = value;
        }
        finally
        {
            _suppressCollapseToolCallsChange = false;
        }
    }


    private void UpdateMessagePartVisibility(ChatMessage message)
    {
        message.UpdateMessagePartVisibilitySettings(ActiveChatShowThinking, ActiveChatShowToolCalls, ActiveChatCollapseThinking, ActiveChatCollapseToolCalls);
    }


    private void ReprocessChatHistory()
    {
        if (_currentChatSession == null)
        {
            return;
        }

        // Update visibility settings on all existing message parts
        foreach (var message in _currentChatSession.Messages)
        {
            UpdateMessagePartVisibility(message);
        }
    }

}
