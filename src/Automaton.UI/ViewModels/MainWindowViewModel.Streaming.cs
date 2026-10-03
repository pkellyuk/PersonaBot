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
                AutomatonDebug.Log($"[UIUPDATE] Removing empty streaming message");
                session.Messages.Remove(streamingMessage);
                streamingMessage = null;
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(fallbackAssistantText))
        {
            AutomatonDebug.Log($"[UIUPDATE] Finalizing assistant message: {fallbackAssistantText}");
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
            AutomatonDebug.Log($"[UIUPDATE] Removing rejected streaming message");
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
                    AutomatonDebug.Log($"[UIUPDATE] Appending assistant message content: {message.Content}");
                    GetOrCreateAssistantUiMessage(session).AppendContent(message.Content);
                    break;
                case UIMessageType.ToolMessage:
                    AutomatonDebug.Log($"[UIUPDATE] Appending tool message: {message.Content}");
                    AddToolActivityEntry(session, CreateGenericToolActivityEntry(message.Content));
                    break;
                case UIMessageType.ToolResult:
                    if (message.IsError)
                    {
                        AutomatonDebug.Log($"[UIUPDATE] Appending tool result error: {message.Content}");
                        session.Messages.Add(ChatMessage.ErrorMessage(message.Content));
                    }
                    else
                    {
                        AutomatonDebug.Log($"[UIUPDATE] Appending tool result: {message.Content}");
                        AddToolActivityEntry(session, CreateGenericToolActivityEntry(message.Content));
                    }
                    break;
                case UIMessageType.Error:
                    AutomatonDebug.Log($"[UIUPDATE] Appending error: {message.Content}");
                    session.Messages.Add(ChatMessage.ErrorMessage(message.Content));
                    break;
                default:
                    AutomatonDebug.Log($"[UIUPDATE] Appending system message: {message.Content}");
                    // A tool's status line ("Background job started: ...") is shown here and
                    // nowhere else: the transcript never holds it. Marked as a transcript
                    // message it made every later reconcile count rows the saved copy could
                    // not have, and the view was rebuilt without them (3 Oct 2026).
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
