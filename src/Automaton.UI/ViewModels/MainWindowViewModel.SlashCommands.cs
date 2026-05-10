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
    // SLASH COMMAND HANDLERS
    // ============================================================================


    private SlashCommandResult HandleQuitCommand()
    {
        InputText = string.Empty;
        AddUserMessage("/quit");
        AddSystemMessage("Goodbye!");
        return SlashCommandResult.Exit;
    }


    private SlashCommandResult HandleShowContextCommand()
    {
        if (_context == null)
        {
            AddSystemMessage("Context not available");
            return SlashCommandResult.Handled;
        }

        InputText = string.Empty;
        AddUserMessage("/showcontext");

        var estimatedTokens = ConversationContextCompressor.EstimateTokens(_context.Messages);
        var messageCount = _context.Messages.Count;
        var userMessageCount = _context.Messages.Count(m => m.Role == "user");
        var assistantMessageCount = _context.Messages.Count(m => m.Role == "assistant");
        var toolMessageCount = _context.Messages.Count(m => m.Role == "tool");
        var compressionThreshold = _compressionSettings?.GetCompressionTriggerTokens() ?? 0;

        var contextInfo = $"=== Context Snapshot ===" +
        $"\nEstimated tokens: {estimatedTokens}" +
        $"\nCompression threshold: {compressionThreshold} tokens" +
        $"\nTotal messages: {messageCount}" +
        $"\n  - User: {userMessageCount}" +
        $"\n  - Assistant: {assistantMessageCount}" +
        $"\n  - Tool: {toolMessageCount}" +
        $"\n======================";

        AddSystemMessage(contextInfo);
        UpdateContextUsage();
        return SlashCommandResult.Handled;
    }


    private SlashCommandResult HandleClearCodeCommand()
    {
        InputText = string.Empty;
        AddUserMessage("/clearcode");
        AddSystemMessage("Code preview cleared (no code preview to clear)");
        return SlashCommandResult.Handled;
    }


    private SlashCommandResult HandleClearCommand()
    {
        if (_context == null)
        {
            AddSystemMessage("Context not available");
            return SlashCommandResult.Handled;
        }

        InputText = string.Empty;
        AddUserMessage("/clear");

        // Keep only the system message
        var systemMessage = _context.Messages.FirstOrDefault(m => m.Role == "system");
        _context.Messages = new List<Message>();
        if (systemMessage != null)
        {
            _context.Messages.Add(systemMessage);
        }

        // Generate new MessageId
        _context.MessageId = Guid.NewGuid().ToString();

        // Clear UI messages
        Messages.Clear();
        Messages.Add(ChatMessage.SystemMessage("Conversation cleared"));

        UpdateContextUsage();
        return SlashCommandResult.Handled;
    }

}
