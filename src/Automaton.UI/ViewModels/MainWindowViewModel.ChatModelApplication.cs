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
    // CHAT MODEL APPLICATION
    // ============================================================================




    private async Task<bool> EnsureChatModelAppliedAsync(ChatSessionState session, bool updateStatusText = false)
    {
        if (_serviceProvider == null)
        {
            return true;
        }

        if (session.IsRemoteConversation)
        {
            RefreshChatModelOptions(session);
            if (updateStatusText && ReferenceEquals(session, _currentChatSession))
            {
                StatusText = $"Model switched to: {SelectedChatModel?.ModelId ?? "default"}";
            }

            return true;
        }

        var config = LoadCurrentAppConfig();
        if (config == null)
        {
            return false;
        }

        var selection = ResolveSessionChatModelSelection(config, session, out var fellBackToDefault);
        if (fellBackToDefault)
        {
            session.SelectedProviderKey = null;
            session.SelectedModelId = null;
        }

        var providerFactory = _serviceProvider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
        _aiProvider = providerFactory.CreateProvider(selection.ProviderKey, selection.ProviderConfig);

        if (_llmConfig != null)
        {
            _llmConfig.Model = selection.ModelId;
            _llmConfig.Provider = selection.ProviderKey;
            _llmConfig.ContextLimitTokens = selection.ProviderConfig.MaxContextTokens ?? config.Llm.ContextLimitTokens;
            _compressionSettings = BuildCompressionSettings(_llmConfig, selection.ProviderConfig);
        }

        ModelName = $"Model: {selection.ModelId}";
        if (updateStatusText && ReferenceEquals(session, _currentChatSession))
        {
            StatusText = $"Model switched to: {selection.ModelId}";
        }

        RefreshChatModelOptions(session);

        if (ReferenceEquals(session, _currentChatSession))
        {
            UpdateContextUsage();
        }

        if (fellBackToDefault)
        {
            await SaveConversationStateAsync(session, updateMetadata: false);
        }

        return true;
    }
}
