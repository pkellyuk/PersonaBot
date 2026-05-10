using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // TOOL AND STREAMING UI METHODS
    // ============================================================================

        private static ChatMessage GetOrCreateStreamingAssistantUiMessage(ChatSessionState session, ref ChatMessage? streamingMessage)
        {
            if (streamingMessage != null &&
                (!session.Messages.Contains(streamingMessage) ||
                 !ReferenceEquals(session.Messages.LastOrDefault(), streamingMessage)))
            {
                streamingMessage.IsStreaming = false;
                streamingMessage = null;
            }

            if (streamingMessage == null)
            {
                streamingMessage = ChatMessage.AssistantMessage(string.Empty);
                session.Messages.Add(streamingMessage);
            }

            streamingMessage.IsStreaming = true;
            return streamingMessage;
        }

        private static ChatMessage GetOrCreateAssistantUiMessage(ChatSessionState session)
        {
            if (session.Messages.LastOrDefault() is { Kind: ChatMessage.ChatMessageKind.Assistant } lastAssistantMessage)
            {
                return lastAssistantMessage;
            }

            var assistantMessage = ChatMessage.AssistantMessage(string.Empty);
            session.Messages.Add(assistantMessage);
            return assistantMessage;
        }

        private void AddToolActivityEntry(ChatSessionState session, ToolActivityEntry entry)
        {
            var assistantMessage = GetOrCreateAssistantUiMessage(session);
            assistantMessage.AddToolEntry(entry);
        }

}
