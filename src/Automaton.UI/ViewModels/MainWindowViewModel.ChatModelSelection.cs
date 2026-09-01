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
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(ResolveSessionChatModelSelection)} - sessionKey={session?.Key}, selectedProvider='{session?.SelectedProviderKey}', selectedModel='{session?.SelectedModelId}'");

        fellBackToDefault = false;

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (session == null)
        {
            throw new ArgumentNullException(nameof(session));
        }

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
                var currentProviderModel = ConversationModelResolver.ResolveProviderModelId(config, session.SelectedProviderKey, selectedProviderConfig);
                if (!string.Equals(session.SelectedModelId!.Trim(), currentProviderModel, StringComparison.OrdinalIgnoreCase))
                {
                    // The provider's model has changed since this override was saved.
                    // Clear the stale override and fall back to the (updated) default.
                    fellBackToDefault = true;
                    var replacement = ResolveDefaultChatModelSelection(config);

                    // This used to happen in silence. It is the single event that changes
                    // which model answers, and nothing anywhere recorded it - which is why
                    // a chat could quietly move off the model its label still showed.
                    AutomatonDebug.LogWarning(
                        $"[MainWindowViewModel] {nameof(ResolveSessionChatModelSelection)}: DROPPING stale override {session.SelectedProviderKey}:{session.SelectedModelId} for {session.Key} - provider '{session.SelectedProviderKey}' now resolves to '{currentProviderModel}'; falling back to default {replacement.ProviderKey}:{replacement.ModelId}");

                    return replacement;
                }
            }

            var selectedModelId = string.IsNullOrWhiteSpace(session.SelectedModelId)
            ? ConversationModelResolver.ResolveProviderModelId(config, session.SelectedProviderKey, selectedProviderConfig)
            : session.SelectedModelId!.Trim();

            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ResolveSessionChatModelSelection)} - honouring override {session.SelectedProviderKey}:{selectedModelId}");
            return new ResolvedChatModelSelection(
            session.SelectedProviderKey,
            selectedModelId,
            selectedProviderConfig,
            false);
        }

        fellBackToDefault = !string.IsNullOrWhiteSpace(session.SelectedProviderKey) || !string.IsNullOrWhiteSpace(session.SelectedModelId);
        var fallback = ResolveDefaultChatModelSelection(config);

        if (fellBackToDefault)
        {
            AutomatonDebug.LogWarning(
                $"[MainWindowViewModel] {nameof(ResolveSessionChatModelSelection)}: DROPPING override {session.SelectedProviderKey ?? "(none)"}:{session.SelectedModelId ?? "(none)"} for {session.Key} - that provider is missing or disabled here; falling back to default {fallback.ProviderKey}:{fallback.ModelId}");
        }

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ResolveSessionChatModelSelection)} - using default {fallback.ProviderKey}:{fallback.ModelId}, fellBackToDefault={fellBackToDefault}");
        return fallback;
    }




    private static ResolvedChatModelSelection ResolveDefaultChatModelSelection(AppConfig config)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var resolution = ConversationModelResolver.ResolveDefault(config);
        if (string.Equals(resolution.ProviderKey, ConversationModelResolver.UnknownProviderKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("No enabled LLM providers are configured.");
        }

        return new ResolvedChatModelSelection(
        resolution.ProviderKey,
        resolution.ModelId,
        resolution.ProviderConfig,
        true);
    }

}
