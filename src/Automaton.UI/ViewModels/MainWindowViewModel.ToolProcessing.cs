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
    // TOOL PROCESSING AND LOADING NOTIFICATIONS
    // ============================================================================



    private async Task BeginConversationLoadingNotificationAsync(
        string threadName,
        int? messageCount = null,
        int? totalMessageCount = null,
        int? firstMessageIndex = null)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            string message;
            if (firstMessageIndex.HasValue && messageCount.HasValue && totalMessageCount.HasValue)
            {
                var lastIndex = firstMessageIndex.Value + messageCount.Value - 1;
                message = $"Loading messages {firstMessageIndex.Value}-{lastIndex} of {totalMessageCount.Value}...";
            }
            else if (messageCount.HasValue && totalMessageCount.HasValue)
            {
                message = $"Loading messages 1-{messageCount.Value} of {totalMessageCount.Value}...";
            }
            else if (messageCount.HasValue)
            {
                message = $"Loading {messageCount.Value} messages...";
            }
            else
            {
                message = $"Loading large conversation...";
            }

            NotificationViewModel?.Dispose();
            NotificationViewModel = new CompactionNotificationDialogViewModel
            {
                Title = $"Loading '{threadName}'",
                Message = message,
                OnClose = CloseCompactionNotification
            };
            ShowNotification = true;
        });
    }



    private async Task ProcessToolCallsAsync(List<ToolCallRequest> toolCalls, ChatSessionState session)
    {
        if (_toolRegistry == null || session.Context == null) return;

        foreach (var toolCall in toolCalls)
        {
            var toolEntry = CreateToolCallActivityEntry(
            toolCall.Tool,
            DeserializeToolArgumentsSafely(toolCall.Arguments));

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                AddToolActivityEntry(session, toolEntry);
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            });

            try
            {
                var tool = await _toolRegistry.GetToolAsync(toolCall.Tool);
                if (tool == null)
                {
                    throw new InvalidOperationException($"Tool not found: {toolCall.Tool}");
                }

                session.Context.CallId = toolCall.Id;
                var result = await tool.ExecuteAsync(toolCall.Arguments, session.Context);

                var truncatedResult = ToolResultContextSanitizer.SanitizeForConversation(toolCall.Tool, result);
                session.Context.Messages.Add(CreateToolMessage(toolCall, truncatedResult));

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    AddToolActivityEntry(session, CreateToolResultActivityEntry(toolCall.Tool, result));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    {
                        OnRequestScrollToBottom();
                    }
                });
            }
            catch (Exception ex)
            {
                session.Context.Messages.Add(CreateToolErrorMessage(toolCall, ex));

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var errorMessage = $"Tool error: {ex.Message}\n\n--- Stack Trace ---\n{ex.StackTrace}";
                    session.Messages.Add(ChatMessage.ErrorMessage(errorMessage));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    {
                        OnRequestScrollToBottom();
                    }
                });
            }
        }
    }

}
