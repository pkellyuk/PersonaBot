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
    // CONTEXT AND PROMPT BUILDING
    // ============================================================================



    private ToolContext CreateConversationContext(string workingDirectory, ChatSessionState? session = null, Project? project = null)
    {
        var context = new ToolContext
        {
            SessionId = Guid.NewGuid().ToString(),
            MessageId = Guid.NewGuid().ToString(),
            Agent = "desktop",
            Directory = workingDirectory,
            Worktree = workingDirectory,
            ProjectId = project?.Id,
            ProjectName = project?.Name,
            ProjectPath = project?.FolderPath,
            CancellationToken = CancellationToken.None,
            Messages = new List<Message>(),
            UIMessageCallback = message => HandleUIMessage(session ?? _currentChatSession!, message),
            AskPermissionCallback = RequestPermissionAsync,
            AskQuestionCallback = RequestQuestionAsync
        };

        context.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "system",
            Content = GetSystemPrompt(project)
        });

        return context;
    }



    private string BuildBaseSystemPrompt(Project? project = null)
    {
        var template = _settingsService?.LoadSystemPromptTemplate();
        return Services.SystemPromptTemplate.Resolve(template, project);
    }








    private AppConfig? LoadCurrentAppConfig()
    {
        if (_serviceProvider == null)
        {
            return null;
        }

        try
        {
            var configService = _serviceProvider.GetRequiredService<Core.Services.IConfigService>();
            return configService.LoadOrCreateConfig();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Failed to load app config for roles: {ex.Message}");
            return null;
        }
    }

}
