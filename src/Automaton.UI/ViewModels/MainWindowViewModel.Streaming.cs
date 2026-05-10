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
    // STREAMING AND UI UPDATE HELPERS
    // ============================================================================



    private static void FinalizeStreamingAssistantUiMessage(
    ChatSessionState session,
    AIResponse response,
    StringBuilder bufferedAssistantText,
    ref ChatMessage? streamingMessage)
    {
        string bufferedText;
        var hadBufferedText = false;
        lock (bufferedAssistantText)
        {
            hadBufferedText = bufferedAssistantText.Length > 0;
            bufferedText = bufferedAssistantText.ToString();
            bufferedAssistantText.Clear();
        }

        var fallbackAssistantText = string.IsNullOrWhiteSpace(response.Text)
        ? bufferedText
        : response.Text;

        if (streamingMessage != null && !ReferenceEquals(session.Messages.LastOrDefault(), streamingMessage))
        {
            streamingMessage.IsStreaming = false;
            streamingMessage = null;
        }

        if (streamingMessage != null)
        {
            streamingMessage.FlushStreamingContent();

            if (response.ToolCalls.Count == 0 &&
                string.IsNullOrWhiteSpace(streamingMessage.Content) &&
                !string.IsNullOrWhiteSpace(fallbackAssistantText))
            {
                streamingMessage.Content = fallbackAssistantText;
            }

            streamingMessage.IsStreaming = false;

            if (response.ToolCalls.Count > 0 && !hadBufferedText && !string.IsNullOrWhiteSpace(fallbackAssistantText))
            {
                streamingMessage.AppendContent(fallbackAssistantText);
            }

            if (string.IsNullOrWhiteSpace(streamingMessage.Content) && !streamingMessage.HasToolEntries)
            {
                session.Messages.Remove(streamingMessage);
                streamingMessage = null;
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(fallbackAssistantText))
        {
            session.Messages.Add(ChatMessage.AssistantMessage(fallbackAssistantText));
        }
    }

    private static void RemoveRejectedStreamingAssistantUiMessage(
        ChatSessionState session,
        StringBuilder bufferedAssistantText,
        ref ChatMessage? streamingMessage)
    {
        lock (bufferedAssistantText)
        {
            bufferedAssistantText.Clear();
        }

        if (streamingMessage == null)
        {
            return;
        }

        var canRemove = streamingMessage.IsStreaming &&
                        streamingMessage.MessageIndex < 0 &&
                        ReferenceEquals(session.Messages.LastOrDefault(), streamingMessage);

        streamingMessage.IsStreaming = false;
        if (canRemove && session.Messages.Contains(streamingMessage))
        {
            session.Messages.Remove(streamingMessage);
        }

        streamingMessage = null;
    }



    private Task HandleUIMessage(ChatSessionState session, UIMessage message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            switch (message.Type)
            {
                case UIMessageType.AssistantMessage:
                    GetOrCreateAssistantUiMessage(session).AppendContent(message.Content);
                    break;
                case UIMessageType.ToolMessage:
                    AddToolActivityEntry(session, CreateGenericToolActivityEntry(message.Content));
                    break;
                case UIMessageType.ToolResult:
                    if (message.IsError)
                        session.Messages.Add(ChatMessage.ErrorMessage(message.Content));
                    else
                        AddToolActivityEntry(session, CreateGenericToolActivityEntry(message.Content));
                    break;
                case UIMessageType.Error:
                    session.Messages.Add(ChatMessage.ErrorMessage(message.Content));
                    break;
                default:
                    session.Messages.Add(ChatMessage.SystemMessage(message.Content));
                    break;
            }

            // Update context usage after each message to keep the UI count current
            UpdateSessionContextUsage(session);

            // Auto-scroll if at bottom
            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            {
                ShowScrollArrow = false;
                OnRequestScrollToBottom();
            }
        });
        return Task.CompletedTask;
    }

}
