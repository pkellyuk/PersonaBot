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
    // CHAT MODEL SELECTION HELPERS
    // ============================================================================




    private ChatModelOption? ResolveSelectedChatModelOption(ChatSessionState session, IReadOnlyList<ChatModelOption> options)
    {
        if (!string.IsNullOrWhiteSpace(session.SelectedProviderKey))
        {
            var selected = options.FirstOrDefault(option =>
            !option.IsDefault
            && string.Equals(option.ProviderKey, session.SelectedProviderKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(option.ModelId, session.SelectedModelId, StringComparison.OrdinalIgnoreCase));

            if (selected != null)
            {
                return selected;
            }
        }

        return options.FirstOrDefault(option => option.IsDefault) ?? options.FirstOrDefault();
    }



    private static ResolvedChatModelSelection ResolveSessionChatModelSelection(AppConfig config, ChatSessionState session, out bool fellBackToDefault)
    {
        fellBackToDefault = false;

        if (!string.IsNullOrWhiteSpace(session.SelectedProviderKey)
        && config.Providers.TryGetValue(session.SelectedProviderKey, out var selectedProviderConfig)
        && selectedProviderConfig.Enabled)
        {
            // If the session had a specific model override, check whether that model
            // still matches what this provider would resolve to.  When a user changes
            // the provider's DefaultModel in Settings the persisted session can carry
            // a stale model ID that no longer exists in the combobox options, causing
            // the UI to fall back to "Default" while the provider is still created
            // with the old model string.  Detect and clear the stale override so the
            // updated provider config takes effect.
            if (!string.IsNullOrWhiteSpace(session.SelectedModelId))
            {
                var currentProviderModel = ResolveProviderModelId(config, session.SelectedProviderKey, selectedProviderConfig);
                if (!string.Equals(session.SelectedModelId!.Trim(), currentProviderModel, StringComparison.OrdinalIgnoreCase))
                {
                    // The provider's model has changed since this override was saved.
                    // Clear the stale override and fall back to the (updated) default.
                    fellBackToDefault = true;
                    return ResolveDefaultChatModelSelection(config);
                }
            }

            var selectedModelId = string.IsNullOrWhiteSpace(session.SelectedModelId)
            ? ResolveProviderModelId(config, session.SelectedProviderKey, selectedProviderConfig)
            : session.SelectedModelId!.Trim();

            return new ResolvedChatModelSelection(
            session.SelectedProviderKey,
            selectedModelId,
            selectedProviderConfig,
            false);
        }

        fellBackToDefault = !string.IsNullOrWhiteSpace(session.SelectedProviderKey) || !string.IsNullOrWhiteSpace(session.SelectedModelId);
        return ResolveDefaultChatModelSelection(config);
    }




    private static ResolvedChatModelSelection ResolveDefaultChatModelSelection(AppConfig config)
    {
        if (config.Providers.TryGetValue(config.DefaultProvider, out var defaultProviderConfig) && defaultProviderConfig.Enabled)
        {
            return new ResolvedChatModelSelection(
            config.DefaultProvider,
            ResolveProviderModelId(config, config.DefaultProvider, defaultProviderConfig),
            defaultProviderConfig,
            true);
        }

        foreach (var provider in config.Providers)
        {
            if (!provider.Value.Enabled)
            {
                continue;
            }

            return new ResolvedChatModelSelection(
            provider.Key,
            ResolveProviderModelId(config, provider.Key, provider.Value),
            provider.Value,
            true);
        }

        throw new InvalidOperationException("No enabled LLM providers are configured.");
    }

}
